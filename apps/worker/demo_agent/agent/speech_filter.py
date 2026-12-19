"""Speech filter (04-worker.md section 9.2; CLAUDE.md hard rules 8 and 9).

Applied to streamed agent text before TTS, one sentence at a time:

0. Every sentence (and every retrieved chunk) is normalised first: Unicode NFKC (fullwidth dollar and digits
   become ASCII), Unicode format characters (category Cf, e.g. zero-width space) removed. Matching and the
   spoken text both use the normalised form. For matching only, spelled numbers become digits
   ("five hundred" -> "500").
1. Claims (hard rule 8): pricing/discounts/free offers, security/compliance, limits/quotas, SLAs/uptime and
   integrations are spoken only when a knowledge chunk retrieved in this turn supports them: every number
   (as a whole token, with its currency/percent unit when the sentence gives one) must sit in the SAME chunk
   as the claim's key phrases, and the chunk must state the phrase with the same polarity ("not SOC 2
   certified" does not support "SOC 2 certified"). Otherwise the sentence becomes the "will confirm" line
   (spoken once per turn) and the original claim is returned as an open question.
2. Never spoken, even when a chunk mentions them (hard rule 9): offers and negotiation ("special price",
   "waive", "I can do better", "on the house"), delivery-date promises and roadmap statements.
3. A claim split over a sentence boundary ("Pricing starts at 49." + "Dollars a month.") is caught by checking
   each sentence together with the previous sentence of the same turn; the current sentence is filtered.
4. Markdown, URLs, bullet characters and emojis are stripped. A URL is replaced by "I'll share the link in the
   chat." (both channels; once per turn).
5. At most 3 sentences per uninterrupted agent turn unless the buyer asked for detail.

`FilterOutcome.filtered` is True when the meaning changed (sentence replaced or dropped); cosmetic clean-up
only adds a reason.
"""

from __future__ import annotations

import re
import unicodedata
from bisect import bisect_left, bisect_right
from collections.abc import Callable, Iterable, Sequence
from dataclasses import dataclass
from functools import lru_cache

DEFAULT_MAX_SENTENCES = 3
LINK_LINE = "I'll share the link in the chat."
MAX_OPEN_QUESTION_CHARS = 300
_MIN_WORDS_AFTER_URL = 3
_NEGATION_WINDOW_WORDS = 4
_POST_NEGATION_WORDS = 6

# --- normalisation ------------------------------------------------------------------------------------------
_APOSTROPHES = str.maketrans({"\u2019": "'", "\u2018": "'", "\u02bc": "'"})


def _words(text: str) -> list[str]:
    return text.split()


def normalize_text(text: str) -> str:
    """NFKC, drop format characters (zero-width space/joiner, BOM, soft hyphen), straighten apostrophes."""
    nfkc = unicodedata.normalize("NFKC", text)
    return "".join(ch for ch in nfkc if unicodedata.category(ch) != "Cf").translate(_APOSTROPHES)


_ONES = _words(
    "zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen"
    " seventeen eighteen nineteen"
)
_TENS = _words("twenty thirty forty fifty sixty seventy eighty ninety")
_NUM_WORDS: dict[str, int] = {w: i for i, w in enumerate(_ONES)}
_NUM_WORDS |= {w: 10 * (i + 2) for i, w in enumerate(_TENS)}
_NUM_WORDS |= {"hundred": 100, "thousand": 1_000, "million": 1_000_000, "billion": 1_000_000_000}
_NUM_WORD_ALT = "|".join(sorted(_NUM_WORDS, key=len, reverse=True))
SPELLED_NUMBER = re.compile(rf"(?i)\b(?:{_NUM_WORD_ALT})(?:(?:[\s-]+|\s+and\s+)(?:{_NUM_WORD_ALT}))*\b")


def spelled_value(phrase: str) -> int:
    """`five hundred` -> 500, `twenty-five thousand` -> 25000 (English only)."""
    total = current = 0
    for word in re.findall(r"[a-z]+", phrase.lower()):
        if word == "and":
            continue
        value = _NUM_WORDS[word]
        if value == 100:
            current = max(current, 1) * 100
        elif value >= 1_000:
            total += max(current, 1) * value
            current = 0
        else:
            current += value
    return total + current


def _digitize(text: str) -> str:
    return SPELLED_NUMBER.sub(lambda m: str(spelled_value(m.group(0))), text)


# --- claim patterns (matched on normalised, digitised, lower-cased text) ------------------------------------
_NUMBER = r"\d[\d,]*(?:\.\d+)?"
_UNITS: dict[str, str] = {
    "$": "usd", "us$": "usd", "usd": "usd", "dollar": "usd", "dollars": "usd", "buck": "usd", "bucks": "usd",
    "cent": "cent", "cents": "cent",
    "₹": "inr", "rs": "inr", "inr": "inr", "rupee": "inr", "rupees": "inr", "paise": "paise",
    "€": "eur", "eur": "eur", "euro": "eur", "euros": "eur",
    "£": "gbp", "gbp": "gbp", "pound": "gbp", "pounds": "gbp", "quid": "gbp",
    "¥": "yen", "jpy": "yen", "yen": "yen", "yuan": "cny", "rmb": "cny", "cny": "cny",
    "chf": "chf", "franc": "chf", "francs": "chf", "aed": "aed", "dirham": "aed", "dirhams": "aed",
    "r$": "brl", "brl": "brl", "reais": "brl", "₩": "krw", "krw": "krw",
    "lakh": "lakh", "lakhs": "lakh", "crore": "crore", "crores": "crore",
    "%": "pct", "percent": "pct", "percentage": "pct", "pct": "pct",
}  # fmt: skip
_PREFIX_UNIT = r"(?:us\$|r\$|[$₹€£¥₩]|rs\.?|inr|usd|eur|gbp|jpy|cny|rmb|chf|aed|brl|krw)"
_SUFFIX_UNIT = (
    r"(?:[$₹€£¥₩%]|(?:dollars?|bucks?|cents?|usd|rupees?|rs|inr|paise|euros?|eur|pounds?|quid|gbp|yen|jpy"
    r"|yuan|rmb|cny|francs?|chf|dirhams?|aed|reais|brl|krw|lakhs?|crores?|percent(?:age)?|per\s?cent|pct)\b)"
)
_RATE = (
    r"(?:per|/|a|an|each)\s?(?:seat|user|month|mo|year|yr|annum|licen[cs]e|head|agent|member|host|node)s?\b"
)
MONEY = re.compile(
    rf"(?<![a-z0-9])(?P<pu>{_PREFIX_UNIT})\s?(?P<pn>{_NUMBER})"
    rf"|(?P<sn>{_NUMBER})\s?(?P<su>{_SUFFIX_UNIT})"
    rf"|(?P<rn>{_NUMBER})\s?{_RATE}"
)
_ALL_NUMBERS = re.compile(_NUMBER)

# (pattern, keys a supporting chunk must contain (any of), check polarity)
_Rule = tuple[re.Pattern[str], tuple[str, ...], bool]
_FREE_KEYS = ("free", "no cost", "no charge", "no extra cost", "no additional cost", "complimentary")
PRICE_RULES: tuple[_Rule, ...] = (
    (re.compile(r"\bdiscount(?:s|ed|ing)?\b"), ("discount*",), True),
    (
        re.compile(
            r"\bfree (?:for|of charge|plan|tier|trial|version|forever)\b|\bfor free\b|\bcomplimentary\b"
            r"|\b(?:at )?no (?:extra |additional )?(?:cost|charge)\b"
        ),
        _FREE_KEYS,
        False,
    ),
    (re.compile(r"\bhalf[- ](?:price|off)\b"), ("half",), False),
    (re.compile(r"\bdeal\b(?!\s+with)"), ("deal",), False),
)
COMPLIANCE = re.compile(
    r"\b(?:soc ?[123]|iso ?27001|iso ?27701|hipaa|gdpr|dpdp|ccpa|fedramp|hitrust|pci(?:[ -]?dss)?"
    r"|certifi(?:ed|cation)|compliant|compliance|encrypt\w*)\b"
)
LIMIT = re.compile(
    rf"\b(?:up ?to|a maximum of|maximum of|max(?:imum)?|at most|no more than|as many as|limited to"
    rf"|a limit of|limit of|capped at)\s+(?P<n>{_NUMBER})(?:\s+(?P<noun>[a-z]+))?"
)
UNLIMITED = re.compile(
    r"\b(?:unlimited|no limits?(?: on)?|quotas?|rate[- ]limit(?:s|ed)?)\b(?:\s+(?P<noun>[a-z]+))?"
)
SLA_RULES: tuple[_Rule, ...] = (
    (re.compile(r"\buptime\b"), ("uptime",), True),
    (re.compile(r"\bslas?\b|\bservice[- ]levels?\b"), ("sla", "slas", "service level*"), True),
    (re.compile(r"\bguarantee[sd]?\b|\bguaranteeing\b"), ("guarant*",), True),
    (re.compile(r"\bdowntime\b"), ("downtime",), True),
)
SLA_PERCENT = re.compile(
    rf"(?P<a>{_NUMBER})\s?(?:%|percent)\s+(?:uptime|availability|sla)"
    rf"|(?:uptime|availability|sla)\s+(?:of\s+|is\s+|at\s+)?(?P<b>{_NUMBER})\s?(?:%|percent)"
)
INTEGRATION = re.compile(
    r"\b(?:(?:native(?:ly)?|built[- ]in|out[- ]of[- ]the[- ]box)\s+)?"
    r"(?:integrat(?:e|es|ed|ion|ions|ing)|connects|syncs|plugs)\s+(?:with|to|into|for)\s+"
    r"(?P<t1>[\w.&'-]+)(?:\s+(?P<t2>[\w.&'-]+))?"
    r"|\b(?:native(?:ly)?|built[- ]in|out[- ]of[- ]the[- ]box)\s+integrat\w*"
)
_INTEGRATION_KEYS = ("integrat*", "connect*", "sync*", "plug*")
_NOUN_STOP = frozenset(
    _words(
        "the a an of per and or to in on for your our their its all any most many other with at is are be"
        " popular existing leading major common"
    )
)

# Hard rule 9: never offered, whatever the knowledge says.
NEVER_OFFER = re.compile(
    r"\b(?:special (?:price|pricing|offer)|waive[sd]?|waiving|negotiat\w*|price[- ]match\w*|just for you"
    r"|(?:i|we) (?:can|could|will|'ll) (?:give|offer|get|throw in) you"
    r"|(?:i|we) (?:can|could) do better"
    r"|match (?:their|that|the|your|its|any|a|competitors?'?s?) (?:price|pricing|quote|offer)"
    r"|(?:lower|reduce|drop|cut|bring down) (?:the |your |our |that |this )?price"
    r"|throw(?:s|ing)? (?:it |that |this )?in\b"
    r"|on the house|(?:extra|additional|further|bigger|deeper) discount"
    r"|(?:a|great|good|better|special) deal\b(?!\s+with))"
)
DELIVERY_PROMISE = re.compile(
    r"\b(?:(?:will|'ll|can|could) (?:be )?(?:deliver|ship|launch|release|ready|available|live)\w*"
    r"|(?:deliver|ship|launch|release)\w* (?:it |this |that )?)"
    r"[^.!?]{0,40}\b(?:by|before|within|in|next|on)\b[^.!?]{0,30}"
    r"(?:\d|monday|tuesday|wednesday|thursday|friday|saturday|sunday|week|month|quarter|year|q[1-4]"
    r"|january|february|march|april|may|june|july|august|september|october|november|december)"
)
ROADMAP = re.compile(
    r"\b(?:coming (?:soon|later|next)|(?:on|in) (?:the|our) roadmap|roadmap"
    r"|next (?:release|version|quarter|update|sprint)|upcoming (?:release|version|feature)s?"
    r"|in the (?:pipeline|works)|future (?:release|version|update)s?|later this (?:year|quarter|month)"
    r"|(?:we|we're|we are|the team is|they're|they are) (?:also )?"
    r"(?:planning|plan|plans|intend|intending|aiming) to\b"
    r"|(?:we|we're|we are|we'll|we will) (?:be )?(?:launch|releas|ship|roll(?:ing)? out)\w*)"
)
_NEVER_RULES = (
    (NEVER_OFFER, "forbidden_offer"),
    (DELIVERY_PROMISE, "delivery_promise"),
    (ROADMAP, "roadmap_promise"),
)

_NEGATORS = frozenset(
    _words(
        "not no never without lacks lack lacking non cannot nor neither isn't aren't doesn't don't"
        " won't can't"
    )
)

_POST_NEGATION = re.compile(
    r"\b(?:not (?:supported|available|offered|included|yet)|unsupported|unavailable)\b"
)
_WORD = re.compile(r"[a-z0-9']+")

# --- clean-up patterns -------------------------------------------------------------------------------------
URL = re.compile(r"(?i)\b(?:https?://|www\.)\S+")
MD_LINK = re.compile(r"\[([^\]]+)\]\((?:[^)]+)\)")
MD_EMPHASIS = re.compile(r"(\*\*|__|\*|`+|~~)")
MD_HEADING = re.compile(r"(?m)^\s{0,3}#{1,6}\s+")
BULLET = re.compile(r"(?m)^\s*(?:[-*+•◦▪‣●○■□►▶✓✔]|\d{1,2}[.)])\s+|[•◦▪‣●○■□►▶✓✔]")
EMOJI = re.compile("[\U0001f000-\U0001faff\U00002600-\U000027bf\U0001f1e6-\U0001f1ff\U00002b00-\U00002bff️‍⃣]+")
_DANGLING_LINK_WORDS = re.compile(r"(?i)(?:\s*\b(?:at|here|see|visit|on|via)\b|\s*[:,;-])+\s*$")
_SPACES = re.compile(r"\s+")
_LETTER = re.compile(r"[^\W\d_]")
# Sentence ends that need no following space: danda/double danda (Indic), Urdu full stop, Arabic question
# mark, Ol Chiki and Meetei Mayek full stops (task 3.4 languages).
_HARD_TERMINATORS = (
    "\u0964\u0965\u06d4\u061f\u1c7e\uabeb"  # danda, double danda, Urdu/Arabic, Ol Chiki, Meetei
)
_TERMINATORS = ".!?" + _HARD_TERMINATORS

# --- sentence splitting ------------------------------------------------------------------------------------
_ABBREVIATIONS = frozenset({"e.g", "i.e", "mr", "mrs", "ms", "dr", "vs", "approx", "jr", "sr"})
_CLOSERS = "\"')]}\u201d\u2019\u00bb"


@dataclass(frozen=True)
class FilterOutcome:
    text: str
    filtered: bool
    reasons: tuple[str, ...]
    open_question: str | None


def normalize_number(raw: str) -> str:
    """`1,200.00` -> `1200`, `2.50` -> `2.5`: commas and trailing decimal zeros do not change a number."""
    value = raw.replace(",", "")
    if "." in value:
        value = value.rstrip("0").rstrip(".")
    return value


Amount = tuple[str, str | None]  # (normalised number, canonical unit or None)


def _unit(token: str) -> str:
    key = re.sub(r"[\s.]+", "", token)
    return _UNITS[key]


def _amounts(text: str) -> list[Amount]:
    """Money/percent/rate amounts in lower-cased, digitised text."""
    out: list[Amount] = []
    for m in MONEY.finditer(text):
        if m.group("pn") is not None:
            out.append((normalize_number(m.group("pn")), _unit(m.group("pu"))))
        elif m.group("sn") is not None:
            out.append((normalize_number(m.group("sn")), _unit(m.group("su"))))
        else:
            out.append((normalize_number(m.group("rn")), None))
    return out


@lru_cache(maxsize=256)
def _key_pattern(key: str) -> re.Pattern[str]:
    """`soc 2` matches `soc2`/`soc-2`/`soc 2`; a trailing `*` makes the key a prefix (`certif*`)."""
    prefix = key.endswith("*")
    words = key.rstrip("*").split()
    body = r"[\s-]*".join(re.escape(w) for w in words)
    return re.compile(rf"\b{body}" + ("" if prefix else r"\b"))


@dataclass(frozen=True)
class _Doc:
    """Normalised, digitised, lower-cased text with word offsets and its number tokens."""

    text: str
    starts: tuple[int, ...]
    words: tuple[str, ...]
    amounts: frozenset[Amount]

    @classmethod
    def of(cls, raw: str) -> _Doc:
        text = _digitize(ascii_digits(normalize_text(raw))).lower()
        matches = list(_WORD.finditer(text))
        amounts = set(_amounts(text)) | {(normalize_number(n), None) for n in _ALL_NUMBERS.findall(text)}
        return cls(
            text, tuple(m.start() for m in matches), tuple(m.group(0) for m in matches), frozenset(amounts)
        )

    def negated(self, start: int, end: int) -> bool:
        first = bisect_right(self.starts, start) - 1
        before = self.words[max(0, first - _NEGATION_WINDOW_WORDS) : max(first, 0)]
        if any(w in _NEGATORS or w.endswith("n't") for w in before):
            return True
        after = " ".join(self.words[bisect_left(self.starts, end) :][:_POST_NEGATION_WORDS])
        return bool(_POST_NEGATION.search(after))

    def has_amount(self, amount: Amount) -> bool:
        value, unit = amount
        if unit is None:
            return any(v == value for v, _ in self.amounts)
        return amount in self.amounts


@dataclass(frozen=True)
class _Term:
    keys: tuple[str, ...]  # any one of them must appear
    negated: bool | None  # None: polarity is not compared

    def found_in(self, doc: _Doc) -> bool:
        for key in self.keys:
            for m in _key_pattern(key).finditer(doc.text):
                if self.negated is None or doc.negated(m.start(), m.end()) == self.negated:
                    return True
        return False


@dataclass(frozen=True)
class _Claim:
    reason: str
    amounts: tuple[Amount, ...]
    terms: tuple[_Term, ...]

    def supported_by(self, chunks: Sequence[_Doc]) -> bool:
        """Each amount must share one chunk with every key phrase; no amount: one chunk with every phrase."""

        def ok(chunk: _Doc, amount: Amount | None) -> bool:
            if amount is not None and not chunk.has_amount(amount):
                return False
            return all(t.found_in(chunk) for t in self.terms)

        if not self.amounts:
            return any(ok(c, None) for c in chunks)
        return all(any(ok(c, a) for c in chunks) for a in self.amounts)


def _term(doc: _Doc, m: re.Match[str], keys: tuple[str, ...], check: bool) -> _Term:
    return _Term(keys, doc.negated(m.start(), m.end()) if check else None)


def _rule_terms(doc: _Doc, rules: Iterable[_Rule]) -> list[_Term]:
    return [_term(doc, m, keys, check) for pattern, keys, check in rules for m in pattern.finditer(doc.text)]


def _noun_term(noun: str | None) -> list[_Term]:
    if noun is None or noun in _NOUN_STOP or noun.isdigit():
        return []
    stem = noun[:-1] if noun.endswith("s") and len(noun) > 3 else noun
    return [_Term((stem + "*",), None)]


def _compliance_key(phrase: str) -> str:
    compact = re.sub(r"[\s-]+", "", phrase)
    for stem in ("encrypt", "certif", "complian", "pci"):
        if compact.startswith(stem):
            return stem + "*"
    match = re.fullmatch(r"([a-z]+)(\d+)", compact)
    return f"{match.group(1)} {match.group(2)}" if match else compact


def _price_claim(doc: _Doc) -> _Claim:
    sla_pcts = {normalize_number(m.group("a") or m.group("b")) for m in SLA_PERCENT.finditer(doc.text)}
    amounts = [a for a in _amounts(doc.text) if not (a[1] == "pct" and a[0] in sla_pcts)]
    return _Claim("unsupported_price", tuple(dict.fromkeys(amounts)), tuple(_rule_terms(doc, PRICE_RULES)))


def _compliance_claim(doc: _Doc) -> _Claim:
    terms = [_term(doc, m, (_compliance_key(m.group(0)),), True) for m in COMPLIANCE.finditer(doc.text)]
    return _Claim("unsupported_compliance", (), tuple(terms))


def _limit_claim(doc: _Doc) -> _Claim:
    amounts: list[Amount] = []
    terms: list[_Term] = []
    for m in LIMIT.finditer(doc.text):
        amounts.append((normalize_number(m.group("n")), None))
        terms += _noun_term(m.group("noun"))
    for m in UNLIMITED.finditer(doc.text):
        word = m.group(0).split()[0]
        keys = ("unlimited", "no limit*") if word in {"unlimited", "no"} else (word.split("-")[0] + "*",)
        terms.append(_Term(keys, None))
        terms += _noun_term(m.group("noun"))
    return _Claim("unsupported_limit", tuple(dict.fromkeys(amounts)), tuple(terms))


def _sla_claim(doc: _Doc) -> _Claim:
    terms = _rule_terms(doc, SLA_RULES)
    pcts = [(normalize_number(m.group("a") or m.group("b")), "pct") for m in SLA_PERCENT.finditer(doc.text)]
    return _Claim("unsupported_sla", tuple(dict.fromkeys(pcts)), tuple(terms))


def _integration_claim(doc: _Doc) -> _Claim:
    terms: list[_Term] = []
    for m in INTEGRATION.finditer(doc.text):
        terms.append(_term(doc, m, _INTEGRATION_KEYS, True))
        target = next((t for t in (m.group("t1"), m.group("t2")) if t and t not in _NOUN_STOP), None)
        if target is not None:
            terms.append(_Term((target.strip(".'-"),), None))
    return _Claim("unsupported_integration", (), tuple(terms))


_CLAIM_BUILDERS = (_price_claim, _compliance_claim, _limit_claim, _sla_claim, _integration_claim)


def ascii_digits(text: str) -> str:
    """Native decimal digits (Devanagari, Arabic-Indic, ...) as ASCII so they match the digits in a chunk."""
    return "".join(str(unicodedata.decimal(ch)) if ch.isdecimal() and not ch.isascii() else ch for ch in text)


# (normalised sentence, retrieved chunk texts of this turn) -> violation reason or None (ADR 0039).
ExtraClaimCheck = Callable[[str, Sequence[str]], str | None]


def _clip(text: str) -> str:
    return text if len(text) <= MAX_OPEN_QUESTION_CHARS else text[: MAX_OPEN_QUESTION_CHARS - 3] + "..."


class SpeechFilter:
    def __init__(
        self,
        will_confirm_line: str,
        *,
        channel: str = "widget",
        max_sentences: int = DEFAULT_MAX_SENTENCES,
        extra_claim_check: ExtraClaimCheck | None = None,
    ) -> None:
        self._will_confirm = will_confirm_line
        self._extra_claim_check = extra_claim_check
        self._chunk_texts: list[str] = []
        self._channel = channel
        self._max_sentences = max_sentences
        self._chunks: list[_Doc] = []
        self._detail = False
        self._spoken = 0
        self._will_confirm_said = False
        self._link_said = False
        self._previous = ""  # previous sentence of this turn, when it carried no violation

    # --- per-turn state ------------------------------------------------------------------------------------
    def set_will_confirm_line(self, line: str) -> None:
        """The reply language changed (voice/language.py): speak the will-confirm line in the new language."""
        self._will_confirm = line

    def new_turn(self, retrieved_texts: Sequence[str], buyer_asked_for_detail: bool = False) -> None:
        self._chunks = []
        self._chunk_texts = []
        self._detail = buyer_asked_for_detail
        self._spoken = 0
        self._will_confirm_said = False
        self._link_said = False
        self._previous = ""
        self.add_retrieved(retrieved_texts)

    def add_retrieved(self, texts: Sequence[str]) -> None:
        self._chunks.extend(_Doc.of(t) for t in texts)
        self._chunk_texts.extend(texts)

    @property
    def sentences_spoken(self) -> int:
        return self._spoken

    # --- filtering -----------------------------------------------------------------------------------------
    def apply(self, sentence: str) -> FilterOutcome:
        reasons: list[str] = []
        text, had_url = self._clean(normalize_text(sentence), reasons)
        previous, self._previous = self._previous, ""
        if not _LETTER.search(text) and not had_url:
            self._previous = text
            return FilterOutcome("", False, tuple(reasons), None)  # list numbers, stray symbols

        question = text
        claim_reason = self._claim_violation(text)
        if claim_reason is None and previous:
            pair = f"{previous.rstrip(_TERMINATORS)} {text}"
            claim_reason = self._claim_violation(pair)
            if claim_reason is not None:
                reasons.append("cross_sentence")
                question = pair
        if claim_reason is not None:
            return self._will_confirm_outcome(claim_reason, question, reasons)

        self._previous = text
        if had_url:
            text = self._with_link_line(text, reasons)
            if not text:
                return FilterOutcome("", True, tuple(reasons), None)
        return self._speak(text, reasons, filtered=False, open_question=None)

    def _will_confirm_outcome(self, claim_reason: str, question: str, reasons: list[str]) -> FilterOutcome:
        reasons.append(claim_reason)
        clipped = _clip(question)
        if self._will_confirm_said:
            reasons.append("will_confirm_already_said")
            return FilterOutcome("", True, tuple(reasons), clipped)
        self._will_confirm_said = True
        return self._speak(self._will_confirm, reasons, filtered=True, open_question=clipped)

    def _speak(
        self, text: str, reasons: list[str], *, filtered: bool, open_question: str | None
    ) -> FilterOutcome:
        if not self._detail and self._spoken >= self._max_sentences:
            reasons.append("sentence_limit")
            return FilterOutcome("", True, tuple(reasons), open_question)
        self._spoken += 1
        return FilterOutcome(text, filtered, tuple(reasons), open_question)

    def _clean(self, sentence: str, reasons: list[str]) -> tuple[str, bool]:
        text = sentence
        if MD_LINK.search(text):
            text = MD_LINK.sub(r"\1", text)
            reasons.append("markdown")
        had_url = bool(URL.search(text))
        if had_url:
            text = URL.sub("", text)
            reasons.append("url")
        if MD_HEADING.search(text) or MD_EMPHASIS.search(text):
            text = MD_EMPHASIS.sub("", MD_HEADING.sub("", text))
            if "markdown" not in reasons:
                reasons.append("markdown")
        if BULLET.search(text):
            text = BULLET.sub(" ", text)
            reasons.append("bullet")
        if EMOJI.search(text):
            text = EMOJI.sub("", text)
            reasons.append("emoji")
        text = _SPACES.sub(" ", text).strip()
        if had_url:
            text = _DANGLING_LINK_WORDS.sub("", text).strip()
        return text, had_url

    def _with_link_line(self, text: str, reasons: list[str]) -> str:
        """URL removed: keep a meaningful rest of the sentence, then (once per turn) the link line."""
        keep = text if len(text.split()) >= _MIN_WORDS_AFTER_URL else ""
        if keep and keep[-1] not in _TERMINATORS:
            keep += "."
        if self._link_said:
            reasons.append("link_line_already_said")
            return keep
        self._link_said = True
        return f"{keep} {LINK_LINE}".strip()

    def claim_violation(self, text: str) -> str | None:
        """The rule a written text (meeting chat, ADR 0038) breaks against this turn's chunks, or None.

        Same claim and never-say checks as `apply`, without the speech clean-up or the sentence budget."""
        return self._claim_violation(normalize_text(URL.sub(" ", text)))

    def _claim_violation(self, text: str) -> str | None:
        doc = _Doc.of(text)
        for pattern, reason in _NEVER_RULES:
            if pattern.search(doc.text):
                return reason
        for build in _CLAIM_BUILDERS:
            claim = build(doc)
            if (claim.amounts or claim.terms) and not claim.supported_by(self._chunks):
                return claim.reason
        if self._extra_claim_check is not None:
            return self._extra_claim_check(text, self._chunk_texts)
        return None

    # --- streaming helper ----------------------------------------------------------------------------------
    def split_sentences(self, buffer: str) -> tuple[list[str], str]:
        """Complete sentences in `buffer` plus the unfinished remainder.

        A sentence ends at `.`, `!` or `?` (plus closing quotes/brackets) followed by whitespace, or at
        a danda or another script's full stop (`_HARD_TERMINATORS`). A dot inside a number (`2.5`) or after a
        known abbreviation (`e.g.`) does not end a sentence; a terminator at the very end of the buffer waits
        for more text (`2.` of `2.5`).
        """
        sentences: list[str] = []
        start = 0
        i = 0
        n = len(buffer)
        while i < n:
            ch = buffer[i]
            if ch in _HARD_TERMINATORS:
                end = self._after_closers(buffer, i + 1)
                start = self._emit(buffer, start, end, sentences)
                i = end
                continue
            if ch in ".!?":
                end = self._after_closers(buffer, i + 1)
                while end < n and buffer[end] in ".!?":
                    end = self._after_closers(buffer, end + 1)
                if end < n and buffer[end].isspace() and not (ch == "." and _is_abbreviation(buffer, i)):
                    start = self._emit(buffer, start, end, sentences)
                    i = end
                    continue
                i = end
                continue
            i += 1
        return sentences, buffer[start:].lstrip()

    @staticmethod
    def _after_closers(buffer: str, i: int) -> int:
        while i < len(buffer) and buffer[i] in _CLOSERS:
            i += 1
        return i

    @staticmethod
    def _emit(buffer: str, start: int, end: int, out: list[str]) -> int:
        piece = buffer[start:end].strip()
        if piece:
            out.append(piece)
        return end


def _is_abbreviation(buffer: str, dot_index: int) -> bool:
    j = dot_index
    while j > 0 and (buffer[j - 1].isalpha() or buffer[j - 1] == "."):
        j -= 1
    word = buffer[j:dot_index].lower()
    return word in _ABBREVIATIONS

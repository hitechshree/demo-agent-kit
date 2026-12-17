"""Speech filter (04-worker.md 9.2; hard rules 8 and 9)."""

from __future__ import annotations

import pytest

from demo_agent.agent.prompts import WILL_CONFIRM_EN
from demo_agent.agent.speech_filter import LINK_LINE, SpeechFilter, normalize_number, spelled_value

PRICING_CHUNK = "Pro plan: $1,200 per year for up to 10 users. Annual billing has a 20% discount."
SECURITY_CHUNK = "Acme is SOC 2 Type II certified. Data is encrypted at rest with AES-256."


def make(retrieved: tuple[str, ...] = (), detail: bool = False, **kwargs: object) -> SpeechFilter:
    f = SpeechFilter(WILL_CONFIRM_EN, **kwargs)  # type: ignore[arg-type]
    f.new_turn(retrieved, buyer_asked_for_detail=detail)
    return f


def test_plain_sentence_passes_unchanged() -> None:
    out = make().apply("This is the sales dashboard.")
    assert out.text == "This is the sales dashboard."
    assert not out.filtered
    assert out.reasons == ()
    assert out.open_question is None


@pytest.mark.parametrize(
    "sentence",
    [
        "The Pro plan costs $1,200 per year.",
        "Pro is $ 1200 a year.",
        "Annual billing has a 20% discount.",
        "You get 20 percent off with annual billing and a discount.",
    ],
)
def test_supported_price_is_spoken(sentence: str) -> None:
    out = make((PRICING_CHUNK,)).apply(sentence)
    assert out.text == sentence
    assert not out.filtered


def test_unsupported_price_becomes_will_confirm_with_open_question() -> None:
    out = make((PRICING_CHUNK,)).apply("The Enterprise plan is $5,000 a year.")
    assert out.text == WILL_CONFIRM_EN
    assert out.filtered
    assert "unsupported_price" in out.reasons
    assert out.open_question == "The Enterprise plan is $5,000 a year."


def test_price_without_any_retrieval_is_filtered() -> None:
    for sentence in ("It is 49 dollars per seat.", "That is Rs. 999 a month.", "Save 15% today."):
        assert make().apply(sentence).filtered


def test_discount_word_without_number_needs_support() -> None:
    assert make().apply("We have a discount for startups.").filtered
    assert not make(("Startups get a discount.",)).apply("We have a discount for startups.").filtered


def test_free_for_needs_support() -> None:
    out = make().apply("It is free for nonprofits.")
    assert out.filtered and "unsupported_price" in out.reasons


def test_deal_with_is_not_a_price_claim() -> None:
    assert not make().apply("It helps you deal with late invoices.").filtered


@pytest.mark.parametrize(
    "sentence",
    [
        "I can give you a special price.",
        "We could waive the setup fee.",
        "Let's negotiate the contract.",
        "That's a great deal for you.",
        "I can offer you 20% off.",
    ],
)
def test_offers_are_never_spoken_even_if_retrieved(sentence: str) -> None:
    retrieved = (PRICING_CHUNK + " special price waive negotiate great deal 20% off",)
    out = make(retrieved).apply(sentence)
    assert out.text == WILL_CONFIRM_EN
    assert "forbidden_offer" in out.reasons


@pytest.mark.parametrize(
    "sentence",
    [
        "The integration will be ready by next month.",
        "We'll ship it within 2 weeks.",
        "It will be available in Q3.",
    ],
)
def test_delivery_promises_are_never_spoken(sentence: str) -> None:
    out = make((sentence,)).apply(sentence)
    assert out.filtered
    assert "delivery_promise" in out.reasons


def test_supported_compliance_claim_is_spoken() -> None:
    f = make((SECURITY_CHUNK,))
    assert not f.apply("Acme is SOC2 certified.").filtered
    assert not f.apply("Your data is encrypted at rest.").filtered


def test_unsupported_compliance_claim_is_filtered() -> None:
    out = make((SECURITY_CHUNK,)).apply("We are HIPAA compliant.")
    assert out.filtered
    assert "unsupported_compliance" in out.reasons
    assert out.open_question == "We are HIPAA compliant."


def test_will_confirm_line_is_spoken_once_per_turn() -> None:
    f = make()
    first = f.apply("It costs $10.")
    second = f.apply("We are GDPR compliant.")
    assert first.text == WILL_CONFIRM_EN
    assert second.text == ""
    assert second.filtered
    assert "will_confirm_already_said" in second.reasons
    assert second.open_question == "We are GDPR compliant."
    f.new_turn(())
    assert f.apply("It costs $10.").text == WILL_CONFIRM_EN


def test_add_retrieved_supports_later_sentences() -> None:
    f = make()
    f.add_retrieved([PRICING_CHUNK])
    assert not f.apply("Pro is $1,200 per year.").filtered


def test_new_turn_forgets_previous_chunks() -> None:
    f = make((PRICING_CHUNK,))
    f.new_turn(())
    assert f.apply("Pro is $1,200 per year.").filtered


def test_markdown_bullets_and_emoji_are_stripped() -> None:
    out = make().apply("- **Reports** show `sales` by [region](https://x.test/r) 🎉")
    assert out.text == "Reports show sales by region"
    assert not out.filtered
    assert set(out.reasons) >= {"markdown", "bullet", "emoji"}


def test_heading_is_stripped() -> None:
    assert make().apply("## Overview of reports").text == "Overview of reports"


def test_url_with_content_keeps_content_and_adds_link_line_once() -> None:
    f = make(channel="meeting")
    out = f.apply("The setup guide explains each step, see https://docs.acme.test/setup")
    assert out.text == f"The setup guide explains each step. {LINK_LINE}"
    assert "url" in out.reasons
    second = f.apply("The API reference is at www.acme.test/api.")
    assert second.text == "The API reference is."
    assert "link_line_already_said" in second.reasons


def test_bare_url_becomes_link_line_then_is_dropped() -> None:
    f = make()
    assert f.apply("https://acme.test").text == LINK_LINE
    out = f.apply("Here: https://acme.test/2")
    assert out.text == ""
    assert out.filtered


def test_sentence_without_letters_is_dropped_silently() -> None:
    f = make()
    out = f.apply("1.")
    assert out.text == ""
    assert not out.filtered
    assert f.sentences_spoken == 0


def test_max_three_sentences_per_turn() -> None:
    f = make()
    outs = [f.apply(f"Sentence {i} is here.") for i in range(5)]
    assert [o.text != "" for o in outs] == [True, True, True, False, False]
    assert outs[3].filtered and "sentence_limit" in outs[3].reasons
    f.new_turn(())
    assert f.apply("Fresh turn.").text == "Fresh turn."


def test_will_confirm_counts_towards_limit_and_keeps_open_question() -> None:
    f = make(max_sentences=1)
    f.apply("Hello there.")
    out = f.apply("It costs $99.")
    assert out.text == ""
    assert "sentence_limit" in out.reasons
    assert out.open_question == "It costs $99."


def test_detail_request_lifts_the_limit() -> None:
    f = make(detail=True)
    assert all(f.apply(f"Point {i} matters.").text for i in range(6))


def test_long_open_question_is_clipped() -> None:
    out = make().apply("It costs $5 " + "and more " * 60)
    assert out.open_question is not None
    assert len(out.open_question) == 300
    assert out.open_question.endswith("...")


@pytest.mark.parametrize(
    ("raw", "expected"), [("1,200", "1200"), ("2.50", "2.5"), ("49.00", "49"), ("7", "7")]
)
def test_normalize_number(raw: str, expected: str) -> None:
    assert normalize_number(raw) == expected


def test_split_sentences_basic_and_remainder() -> None:
    done, rest = make().split_sentences("Hello there! How are you? I am fine. And")
    assert done == ["Hello there!", "How are you?", "I am fine."]
    assert rest == "And"


def test_split_keeps_decimals_and_abbreviations() -> None:
    done, rest = make().split_sentences("Version 2.5 is out, e.g. for Mr. Rao. Next one")
    assert done == ["Version 2.5 is out, e.g. for Mr. Rao."]
    assert rest == "Next one"


def test_split_waits_on_terminator_at_end_of_buffer() -> None:
    done, rest = make().split_sentences("It costs 2.")
    assert done == []
    assert rest == "It costs 2."


def test_split_handles_danda_quotes_and_ellipsis() -> None:
    done, rest = make().split_sentences('यह रिपोर्ट है।अगला पेज "Done." Wait... ok?! Yes')
    assert done == ["यह रिपोर्ट है।", 'अगला पेज "Done."', "Wait...", "ok?!"]
    assert rest == "Yes"


def test_split_empty_buffer() -> None:
    assert make().split_sentences("") == ([], "")


# ------------------------------------------------------------------ hardening (security review, task 1.6)

INTEGRATION_CHUNK = "Acme integrates with Salesforce and HubSpot. Acme does not integrate with SAP."
LIMITS_CHUNK = "The Enterprise plan supports up to 10,000 users. Pro includes unlimited dashboards."
SLA_CHUNK = "Enterprise customers get a 99.9% uptime SLA."


# 1. Spelled numbers and word-only money/discount claims
@pytest.mark.parametrize(
    "sentence",
    [
        "It is five hundred dollars a month.",
        "You get ten percent off.",
        "Twenty-five bucks per seat.",
        "That's two lakh rupees.",
        "It is half price for schools.",
        "Setup is at no charge.",
        "Onboarding is free of charge.",
        "You can use it for free.",
        "Forty nine per user.",
    ],
)
def test_word_only_money_claims_are_filtered(sentence: str) -> None:
    out = make().apply(sentence)
    assert out.text == WILL_CONFIRM_EN
    assert "unsupported_price" in out.reasons


def test_spelled_number_supported_by_digit_chunk() -> None:
    assert (
        not make(("Starter is $500 per month.",)).apply("Starter is five hundred dollars a month.").filtered
    )


# 2. Currency gaps, NFKC and format characters
@pytest.mark.parametrize(
    "sentence",
    ["It is ¥5000.", "It is CHF 90.", "It is AED 300.", "It is R$ 99.", "It is ₩10000.", "It is 30 euros."],
)
def test_more_currencies_are_money(sentence: str) -> None:
    assert "unsupported_price" in make().apply(sentence).reasons


def test_fullwidth_and_zero_width_are_normalised_before_matching() -> None:
    out = make().apply("It costs \uff04\uff11\uff10\uff10.")
    assert "unsupported_price" in out.reasons
    assert out.open_question == "It costs $100."
    assert "unsupported_price" in make().apply("You get a dis\u200bcount.").reasons
    assert "unsupported_price" in make().apply("Save \uff12\uff10\uff05 today.").reasons


def test_spoken_output_is_normalised() -> None:
    out = make().apply("Open the re\u200bports page.")
    assert out.text == "Open the reports page."


# 3. Claim split over a sentence boundary
def test_cross_sentence_money_claim_filters_second_sentence() -> None:
    f = make()
    first = f.apply("Pricing starts at 49.")
    second = f.apply("Dollars a month.")
    assert first.text == "Pricing starts at 49." and not first.filtered
    assert second.text == WILL_CONFIRM_EN
    assert {"cross_sentence", "unsupported_price"} <= set(second.reasons)
    assert second.open_question == "Pricing starts at 49 Dollars a month."


def test_cross_sentence_supported_pair_passes() -> None:
    f = make(("Growth costs 49 dollars a month.",))
    assert not f.apply("Growth starts at 49.").filtered
    assert not f.apply("Dollars a month, billed yearly.").filtered


def test_cross_sentence_window_is_per_turn() -> None:
    f = make()
    f.apply("Pricing starts at 49.")
    f.new_turn(())
    assert not f.apply("Dollars are shown in the chart.").filtered


def test_letterless_sentence_still_feeds_the_window() -> None:
    f = make()
    assert f.apply("49.").text == ""
    assert "cross_sentence" in f.apply("Dollars per seat.").reasons


# 4. Limits, SLAs, integrations, roadmap
@pytest.mark.parametrize(
    ("sentence", "reason"),
    [
        ("It supports up to 50,000 users.", "unsupported_limit"),
        ("You get unlimited reports.", "unsupported_limit"),
        ("API quotas are generous.", "unsupported_limit"),
        ("We have 99.99% uptime.", "unsupported_sla"),
        ("We guarantee uptime.", "unsupported_sla"),
        ("Pro has a 99.5% SLA.", "unsupported_sla"),
        ("It integrates with Workday.", "unsupported_integration"),
        ("There is a native integration for Jira.", "unsupported_integration"),
        ("It connects to Snowflake.", "unsupported_integration"),
    ],
)
def test_rule_8_claim_classes_need_support(sentence: str, reason: str) -> None:
    out = make((LIMITS_CHUNK, SLA_CHUNK, INTEGRATION_CHUNK)).apply(sentence)
    assert out.text == WILL_CONFIRM_EN
    assert reason in out.reasons


@pytest.mark.parametrize(
    "sentence",
    [
        "Enterprise supports up to 10,000 users.",
        "Pro has unlimited dashboards.",
        "Enterprise has 99.9% uptime.",
        "The Enterprise SLA covers uptime.",
        "It integrates with Salesforce.",
        "It natively syncs with HubSpot.",
        "We don't integrate with SAP.",
    ],
)
def test_rule_8_claim_classes_pass_when_supported(sentence: str) -> None:
    assert not make((LIMITS_CHUNK, SLA_CHUNK, INTEGRATION_CHUNK)).apply(sentence).filtered


@pytest.mark.parametrize(
    "sentence",
    [
        "Mobile apps are coming soon.",
        "That is on the roadmap.",
        "It ships in the next release.",
        "We plan to add it next quarter.",
        "We're planning to launch an API.",
        "We will launch SSO.",
    ],
)
def test_roadmap_is_never_spoken_even_if_retrieved(sentence: str) -> None:
    out = make((sentence,)).apply(sentence)
    assert out.filtered
    assert {"roadmap_promise", "delivery_promise"} & set(out.reasons)


# 5. Same-chunk, whole-token, unit-aware and negation-aware support
def test_number_and_phrase_must_be_in_the_same_chunk() -> None:
    chunks = ("Annual billing has a discount.", "Reports load in 20% less time.")
    assert make(chunks).apply("Annual billing has a 20% discount.").filtered


def test_number_must_match_unit() -> None:
    assert make(("Pro is for 5 users.",)).apply("Pro is $5.").filtered
    assert make((PRICING_CHUNK,)).apply("Pro is ₹1,200 a year.").filtered
    assert not make(("Pro is $5 per user.",)).apply("Pro is $5.").filtered


def test_number_matches_whole_tokens_only() -> None:
    assert make(("Pro is $15 per user.",)).apply("Pro is $5 per user.").filtered
    assert make(("Pro is $5.50 per user.",)).apply("Pro is $5 per user.").filtered


@pytest.mark.parametrize(
    ("chunk", "sentence"),
    [
        ("Acme is not SOC 2 certified.", "Acme is SOC 2 certified."),
        ("There is no HIPAA compliance.", "We are HIPAA compliant."),
        ("Acme does not integrate with SAP.", "Acme integrates with SAP."),
        ("Encryption at rest is not supported.", "Encryption at rest is on."),
        ("Annual plans have no discount.", "Annual plans have a discount."),
    ],
)
def test_negated_chunk_does_not_support_claim(chunk: str, sentence: str) -> None:
    assert make((chunk,)).apply(sentence).filtered


def test_negated_claim_supported_by_negated_chunk() -> None:
    assert not make(("Acme is not HIPAA compliant.",)).apply("Acme is not HIPAA compliant.").filtered


# 6. NEVER_OFFER additions
@pytest.mark.parametrize(
    "sentence",
    [
        "I could lower the price for you.",
        "I can do better than that.",
        "We can match their price.",
        "We'll throw in onboarding.",
        "Training is on the house.",
        "I can add an extra discount.",
        "We price match competitors.",
    ],
)
def test_new_forbidden_offers(sentence: str) -> None:
    out = make((PRICING_CHUNK + " " + sentence,)).apply(sentence)
    assert out.text == WILL_CONFIRM_EN
    assert "forbidden_offer" in out.reasons


# 7. False positives stay low
@pytest.mark.parametrize(
    "sentence",
    [
        "Here are 3 reports.",
        "Click the 2 tabs at the top.",
        "Version 2.5 added filters.",
        "This chart shows Q3 revenue by region.",
        "One of the dashboards shows ten customers.",
        "You can connect your account in settings.",
        "Feel free to ask anything.",
        "This page lists open invoices for 2024.",
        "It helps you deal with late invoices.",
    ],
)
def test_plain_counts_and_dates_pass(sentence: str) -> None:
    f = make()
    out = f.apply(sentence)
    assert out.text == sentence
    assert not out.filtered


def test_plain_counts_across_sentences_pass() -> None:
    f = make()
    assert not f.apply("There are 3 reports.").filtered
    assert not f.apply("Users can filter them by month.").filtered


@pytest.mark.parametrize(
    ("phrase", "value"),
    [
        ("five hundred", 500),
        ("twenty-five thousand", 25000),
        ("one hundred and fifty", 150),
        ("two million", 2000000),
    ],
)
def test_spelled_value(phrase: str, value: int) -> None:
    assert spelled_value(phrase) == value

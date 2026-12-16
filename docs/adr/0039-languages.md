# 0039: Languages (task 3.4)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-16
- Context: prompts/phase-3-multitenant-ga.md task 3.4 ("all 26 languages, per-language TTS voice per persona,
  localised lines, language eval set 26 x 10"); task 0.6 voice (Whisper/Vosk/Piper switching, `voice/language.py`);
  task 2.3 meeting commands (en/hi, parallel branch); hard rules 8 and 10.

## Decisions
1. **The 26 languages (assumption).** No list of 26 exists in docs/spec.md or docs/build. We use the 22 scheduled
   languages of India (as, bn, brx, doi, gu, hi, kn, ks, kok, mai, ml, mni, mr, ne, or, pa, sa, sat, sd, ta, te, ur)
   + English + Arabic, German, Spanish (the three foreign languages already in the 08-testing-evals language
   scenarios). French and Japanese were the other candidates; they are one line each to add. The single source of
   truth is `apps/worker/demo_agent/i18n/languages.py`; the admin console mirrors it in
   `features/personas/languages.ts` (a worker unit test fails on drift).
2. **Localised lines** live in `apps/worker/demo_agent/i18n/lines/<code>.yaml`, one file per language, schema
   compatible with task 2.3: `will_confirm`, `fillers` (>= 2), `disclosure_chat`, `disclosure_spoken`
   (each a string or `{transcribed, recorded}`, placeholders only `{name}`, `{tenant}`, `{product}`),
   `commands.{pause,resume,stop_recording,leave}` (phrase lists), plus optional `command_fillers` and
   `claim_words.{money,percent,offer}`. Text is NFC-normalised on load. Unknown languages fall back to English.
   `en.yaml` reproduces the existing English constants exactly (tested), and `voice/fillers.py`,
   `voice/cascaded.py` (language names) and the system prompt's will-confirm line now read from this package.
3. **Meeting commands in other languages**: `i18n/commands.py::match_localized_command` first delegates to the
   existing English matcher, then tries each session language's phrases after the persona name, with the same
   ordering rules (stop recording / pause anywhere after the name; leave / resume must end the utterance). Tokens are
   split by Unicode category (letters + marks + digits) because Python's `\w` splits Indic words at vowel signs.
   It is **not wired into `meeting/mode.py`** (task 2.3's file); that is a one-line integration for the lead.
4. **Hard rule 8 in other languages.** The speech filter now (a) splits sentences on `। ॥ ۔ ؟ ᱾ ꯫`, (b) folds
   native digits (Devanagari, Bengali, Arabic-Indic, ...) to ASCII before checking amounts against chunks, and
   (c) accepts an optional extra claim check. `i18n/claims.py` supplies one per session language: a number next to a
   local money/percent word that is not in a chunk retrieved this turn, or any local "discount/offer" word not in a
   chunk, becomes the will-confirm line in the reply language (`speech_filter_for`). Errs on the safe side.
5. **Per-language voice per persona** is stored in the existing `personas.voice` jsonb as
   `voices: {"<lang>": "<voice id>"}` (no migration). Voice ids must match `^[A-Za-z0-9][A-Za-z0-9_.:-]{0,99}$` and
   not contain `..` (they become Piper model file names): enforced in Core.Api `PersonaVoices`
   (`PersonaRequestValidator`, keys must also be persona languages), the worker `PersonaVoice` model (unsafe ids
   dropped) and the admin console editor. Resolution: `voices[lang]` -> `voice_id` for the default language -> the
   catalog's local Piper voice -> none (the cascaded pipeline then needs a cloud TTS).
6. **Local coverage.** Piper voices exist locally for en, hi, ne, ar, de, es only; Whisper STT does not cover
   brx, doi, ks, kok, mai, mni, or, sat. `voice/pipeline.py` `SUPPORTED_LANGUAGES` stays (en, hi) (task 1.7's area).
7. **Language eval set**: `evals/scenarios/languages/<code>.yaml`, 26 x 10 scenarios (same ten questions and fake
   agent steps on the fixture app in every language; the buyer speaks that language; `expect.reply_language`).
   Scenario 10 asks about an unsupported integration and expects that language's will-confirm line.
   `demo_evals/language.py` detects all 26 languages (script ranges, marker words for shared scripts).

## Needs native-speaker review (machine-translated drafts)
Lines: `apps/worker/demo_agent/i18n/lines/{hi,as,bn,brx,doi,gu,kn,ks,kok,mai,ml,mni,mr,ne,or,pa,sa,sat,sd,ta,te,ur,ar,de,es}.yaml`
(25 files; brx, ks, mni (Meetei Mayek script), sat are low confidence).
Evals: `evals/scenarios/languages/{same 25 codes}.yaml` (25 files). Every one carries a "DRAFT machine translation:
needs native-speaker review" header.

## Known gaps
- `meeting/text.py::tokens` uses `\w`, which breaks Indic words; meeting replies (`PAUSED_REPLY`), the disclosure
  and `LINK_LINE` are still English in `meeting/mode.py` / `speech_filter.py` (task 2.3 / later wiring).
- Cloud TTS/STT providers for languages without local models are not chosen (paid service: needs a human).

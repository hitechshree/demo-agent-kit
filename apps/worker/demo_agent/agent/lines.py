"""Fixed agent lines per reply language (04-worker.md sections 9, 10 and 14).

The loop, the live session and the lifecycle speak these without the LLM. When the reply language switches
mid-session, every fixed line switches with it. Product and feature names never appear in them.
"""

from __future__ import annotations

from dataclasses import dataclass

from demo_agent.agent.prompts import WILL_CONFIRM_EN

LANGUAGE_NAMES = {"en": "English", "hi": "Hindi"}


@dataclass(frozen=True)
class Lines:
    will_confirm: str
    too_many_steps: str
    llm_unavailable: str
    playbook_bridge: str
    idle_prompt: str
    closing: str
    captions_only: str
    reloading: str
    abuse_warning: str


EN = Lines(
    will_confirm=WILL_CONFIRM_EN,
    too_many_steps="Let me try a different way. What would you like to focus on?",
    llm_unavailable="Sorry, I lost my train of thought for a second. Could you say that again?",
    playbook_bridge="Sure, let me show you.",
    idle_prompt="Still there? I can show you something else whenever you're ready.",
    closing="Thanks for your time today. Goodbye!",
    captions_only="My voice is having trouble, so I'll reply in text for now.",
    reloading="One moment, reloading.",
    abuse_warning=(
        "I'm here to show you the product. Let's keep it respectful and on topic, or I'll end the demo."
    ),
)

HI = Lines(
    will_confirm=("अच्छा सवाल है। मैं अंदाज़ा नहीं लगाना चाहती, इसलिए डेमो के बाद टीम आपको इसकी पुष्टि कर देगी।"),
    too_many_steps="चलिए, मैं दूसरे तरीके से कोशिश करती हूँ। आप किस पर ध्यान देना चाहेंगे?",
    llm_unavailable="माफ़ कीजिए, एक पल के लिए बात छूट गई। क्या आप फिर से कह सकते हैं?",
    playbook_bridge="ज़रूर, मैं आपको दिखाती हूँ।",
    idle_prompt="क्या आप अभी भी हैं? जब आप तैयार हों, मैं कुछ और दिखा सकती हूँ।",
    closing="आज समय देने के लिए धन्यवाद। नमस्ते!",
    captions_only="मेरी आवाज़ में दिक्कत है, इसलिए अभी मैं लिखकर जवाब दूँगी।",
    reloading="एक पल, मैं पेज फिर से लोड कर रही हूँ।",
    abuse_warning=(
        "मैं यहाँ आपको प्रोडक्ट दिखाने के लिए हूँ। कृपया बातचीत सम्मानजनक और विषय पर रखें, वरना मुझे डेमो खत्म करना होगा।"
    ),
)

LINES: dict[str, Lines] = {"en": EN, "hi": HI}


def lines_for(language: str) -> Lines:
    """Lines in `language`; English when the language has no translation."""
    return LINES.get(language, EN)


def language_name(language: str) -> str:
    """The `reply_language` prompt variable (`hi` -> `Hindi`)."""
    return LANGUAGE_NAMES.get(language, language)


def localize(text: str, language: str) -> str:
    """A known English fixed line in `language`; any other text unchanged."""
    for name, value in vars(EN).items():
        if value == text:
            return str(getattr(lines_for(language), name))
    return text

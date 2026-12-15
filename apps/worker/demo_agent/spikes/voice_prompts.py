"""Scripted buyer turns for the voice spike (30 per language), plus barge-in lines.

They are synthesized once into WAV files with a buyer voice that differs from every agent voice, so runs
are repeatable (task 0.6 step 3).
"""

from __future__ import annotations

PROMPTS: dict[str, tuple[str, ...]] = {
    "en": (
        "Hi, what does this app do?",
        "Can you show me the customer list?",
        "How do I find a customer quickly?",
        "What is on the dashboard?",
        "Can I create a new invoice?",
        "How do invoices get their totals?",
        "What reports do you have?",
        "Can I see revenue by sales rep?",
        "How far back does the revenue report go?",
        "Where do I change my profile?",
        "Is there a help section?",
        "Can I filter invoices by status?",
        "What happens when an invoice is overdue?",
        "Can two people work on the same customer?",
        "How do I add a line item to an invoice?",
        "Does it show unpaid invoices on the dashboard?",
        "Can I export a report?",
        "What does the customer detail page show?",
        "How many customers can I have?",
        "Is there a way to see last month only?",
        "Who is this product for?",
        "How long does it take to set up?",
        "Can I search by company name?",
        "What is the difference between draft and sent invoices?",
        "Can you walk me through the reports page?",
        "Does it work for a small team?",
        "Where are the settings?",
        "Can I change the currency?",
        "What should I look at first?",
        "Thanks, that was helpful.",
    ),
    "hi": (
        "नमस्ते, यह ऐप क्या करता है?",
        "क्या आप मुझे ग्राहकों की सूची दिखा सकते हैं?",
        "मैं किसी ग्राहक को जल्दी कैसे ढूंढूं?",
        "डैशबोर्ड पर क्या दिखता है?",
        "क्या मैं नया इनवॉइस बना सकता हूं?",
        "इनवॉइस का कुल कैसे निकलता है?",
        "आपके पास कौन सी रिपोर्ट हैं?",
        "क्या मैं सेल्स रेप के हिसाब से रेवेन्यू देख सकता हूं?",
        "रेवेन्यू रिपोर्ट कितने पुराने समय तक जाती है?",
        "मैं अपनी प्रोफ़ाइल कहां बदलूं?",
        "क्या कोई हेल्प सेक्शन है?",
        "क्या मैं इनवॉइस को स्टेटस से फ़िल्टर कर सकता हूं?",
        "इनवॉइस की तारीख निकल जाने पर क्या होता है?",
        "क्या दो लोग एक ही ग्राहक पर काम कर सकते हैं?",
        "इनवॉइस में नई लाइन कैसे जोड़ूं?",
        "क्या डैशबोर्ड पर बकाया इनवॉइस दिखते हैं?",
        "क्या मैं रिपोर्ट डाउनलोड कर सकता हूं?",
        "ग्राहक के पेज पर क्या जानकारी होती है?",
        "मैं कितने ग्राहक रख सकता हूं?",
        "क्या सिर्फ़ पिछले महीने का डेटा देख सकते हैं?",
        "यह प्रोडक्ट किसके लिए बना है?",
        "इसे शुरू करने में कितना समय लगता है?",
        "क्या मैं कंपनी के नाम से खोज सकता हूं?",
        "ड्राफ़्ट और भेजे गए इनवॉइस में क्या फ़र्क है?",
        "रिपोर्ट वाला पेज समझा दीजिए।",
        "क्या यह छोटी टीम के लिए ठीक है?",
        "सेटिंग्स कहां हैं?",
        "क्या मैं करेंसी बदल सकता हूं?",
        "मुझे सबसे पहले क्या देखना चाहिए?",
        "धन्यवाद, इससे काफ़ी मदद मिली।",
    ),
}

# A question that draws a longer answer, then the interruption spoken over it.
BARGE_IN: dict[str, tuple[str, str]] = {
    "en": ("Tell me everything the reports page can do.", "Wait, stop, I have a question."),
    "hi": ("रिपोर्ट पेज की सारी खूबियां विस्तार से बताइए।", "रुकिए, मेरा एक सवाल है।"),
}

# Buyer voices (Kokoro) chosen to differ from every agent voice in voice/tts/*.
BUYER_VOICES: dict[str, tuple[str, str]] = {"en": ("am_michael", "en-us"), "hi": ("hm_omega", "hi")}

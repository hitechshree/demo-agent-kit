# Security overview

This document describes how the AI Demo Agent protects your data, your product and your buyers. It is written for
security and procurement teams evaluating the service. For questions not answered here, or to request our detailed
threat model under NDA, contact your account team.

Where a control is not yet generally available, it is marked **(roadmap)**.

## 1. What the service does with your systems
The agent signs in to a demo account of your web application, operates it in an isolated browser on our side and
streams the screen to your buyer. It never receives access to your production systems beyond the demo account you
give it, and it never installs anything in your application or on your buyer's device. The buyer only needs a web
page (our embeddable widget or a share link) or a meeting invitation.

## 2. Tenant isolation
- **Every record carries its tenant.** Tenant identity is taken only from a verified sign-in token or from the
  service's own internal assignment of a demo, never from data sent by a browser.
- **Database-enforced separation.** Each tenant's rows are protected by database row-level security policies, so a
  query running for one tenant cannot read or change another tenant's data, even if application code has a bug.
- **One demo, one isolated browser, one short-lived runtime.** Each demo session runs in its own isolated runtime with
  its own browser profile. When the session ends the runtime is discarded; nothing (cookies, cache, files, memory) is
  reused for another session or another tenant.
- **Regional data residency.** Each tenant is pinned to one region (India, EU or US). Its data and its demo runtimes
  stay in that region.
- **Network isolation.** Internal components can talk only to the specific components they need (default-deny network
  rules). Demo runtimes accept no inbound connections at all.

## 3. Guardrails on what the agent can do in your product
- **Typed actions only.** The AI model can only request a fixed set of typed actions (navigate, click, type, and
  similar). It never generates code, page selectors or screen coordinates.
- **Every action is checked before it runs.** A rules engine checks each action against your forbidden rules (for
  example "never press Delete account", "never open billing") and against built-in safety rules. A blocked action is
  refused and logged; the model cannot override the check.
- **Allowed addresses only.** The browser may only open addresses matching the allowlist you configure for your app.
  Pop-ups and tabs outside it are closed, downloads are cancelled, and file uploads accept only files from a curated
  sample-file set.
- **Outbound traffic control.** Demo runtimes reach the internet only through a controlled outbound gateway that
  allows the destinations of that session's own allowlist plus the AI and voice services the agent needs, and refuses
  internal and private network addresses. **(roadmap: per-session enforcement at the gateway is being rolled out; the
  in-browser allowlist above is enforced today.)**
- **Prompt-injection defence.** Text shown on screen and text from documents is treated as untrusted data. It is
  clearly separated from instructions, and the agent is instructed never to follow instructions found in it.
  Regardless of what the model decides, the action checks above still apply.
- **Factual claims are grounded.** Pricing, discounts, security or compliance claims, limits, SLAs, integrations and
  roadmap statements are only made when your approved knowledge content supports them in that same answer; otherwise
  the agent says it will confirm and logs an open question for your team. The agent never offers discounts,
  negotiates, promises delivery dates or disparages competitors.
- **Adversarial testing.** Every release is tested against a red-team scenario set (prompt-injection variants,
  cross-tenant probes, abusive requests) in addition to functional tests.

## 4. Credential handling
- **Your demo-account credentials** are stored in a dedicated secrets vault, referenced by name, and read by code only
  at the start of a session. They are never shown to the AI model, never written to logs or events, and never sent to
  any browser or client.
- **Integration tokens** (CRM, calendar, messaging) are stored in the same vault; the database holds only a reference.
- **Share links** are random tokens of which only a one-way hash is stored; they expire and have a usage limit.
- **Widget keys** are publishable by design and only work from the web origins you allow.
- **Our own service keys** are never stored in source code or configuration files; they are injected from the vault at
  runtime.

## 5. Encryption
- **In transit:** all public endpoints require TLS (HTTPS / secure WebSockets). Live audio and video use encrypted
  real-time media transport. **(roadmap: mutual TLS between internal components; today internal traffic is restricted
  by network policy inside a private network.)**
- **At rest:** databases, backups and object storage use storage-level encryption managed by our hosting provider.
  Meeting join links are additionally encrypted at the application level.
- **Visitor network addresses** are never stored in raw form: only a keyed hash, used for abuse protection.

## 6. Data retention and deletion
- Each tenant sets its own retention period (between 7 and 3650 days; default 90). A daily job deletes sessions older
  than that period together with their recordings, transcripts, action logs, briefs and event history, and records the
  deletion in the tenant's audit log.
- **Visitor rights:** your administrators can export or permanently delete everything held about a visitor (by email
  address). Deletion takes effect immediately and is recorded in the audit log.
- Recording can be switched off per tenant, and separately for meetings.

## 7. Personal data and PII masking
- The service stores only what a demo needs: the visitor's name, email and company if they provide them, the
  conversation, and qualification answers.
- **Logs and events never contain** passwords, tokens, API keys, meeting links or passcodes. Email addresses are masked
  (`j***@acme.com`) and phone numbers show only their last two digits.
- **(roadmap)** A per-tenant switch to redact emails and phone numbers from transcripts before they are used for
  analytics.

## 8. Abuse protection
- Rate limits per client address, per tenant and per user on all public endpoints.
- Limits on concurrent demos per tenant and per visitor, and monthly usage allowances with optional hard stop.
- After several demos from the same network within an hour, the widget requires a human-verification challenge.
  **(roadmap: the challenge provider integration; until then such requests are refused.)**
- Sessions end automatically after inactivity and after a maximum duration.

## 9. Audit and monitoring
- Administrative actions such as publishing a product map, changing forbidden rules and visitor data requests are
  written to a per-tenant, append-only audit log (the service cannot update or delete audit entries). **(roadmap:
  audit entries for every configuration change.)**
- Every blocked agent action, failed sign-in to your demo account and provider outage is recorded and alerted on.
- Each session keeps a timestamped event history (what was said, which actions ran, which were blocked) that your
  administrators can review.

## 10. Administrator access
- Administrators sign in through an identity provider using short-lived signed tokens; roles (owner, admin, editor,
  viewer) limit what each user can change.
- **(roadmap)** Single sign-on with your own identity provider (SAML or OIDC) per tenant.

## 11. Meetings
- The agent joins a meeting as a clearly named participant and, on joining, posts a written disclosure that it is an
  AI assistant (and whether the meeting is recorded), followed by a short spoken disclosure.
- It speaks only when addressed, and obeys "pause", "resume", "stop recording" and "leave" within one second.
- Meeting recording is off unless your tenant enables it.

## 12. Secure development
- Every external provider sits behind an interface with a test double; automated tests never use real customer data
  or paid services.
- Code review, automated tests, static checks and the red-team evaluation set run on every change.
- An external penetration test is planned before general availability; a STRIDE threat model per component is
  maintained for it.

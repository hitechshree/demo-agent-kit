# 0047: Admin console: 401 handling and live-stream backoff

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-23
- Context: front-end review 2026-12-22, finding H3. The console had no reaction to an expired access token
  (`silentRenew: false`, no refresh tokens, ADR 0020) and the Live page retried its SSE stream every 5 s forever.

## Decisions
1. **`sessionExpiryInterceptor`** (`core/auth/session-expiry.interceptor.ts`), registered before the OIDC
   `authInterceptor`. On a 401 from a `/v1/` call it asks `AuthService.refreshSession()` for one silent refresh
   (`OidcSecurityService.forceRefreshSession()`, shared between concurrent callers, 10 s timeout) and retries the
   request once, so the retry carries the new token. If the refresh fails, or the retry is still 401,
   `AuthService.sessionExpired()` calls `logoffLocal()` and navigates to `/login`. Non-API calls (the IdP) are not
   touched, so a refresh cannot loop.
2. **Live stream** (`LiveStore`): a 401 gets the same one refresh; on failure the store stops and the session ends as
   above. A 403 stops reconnecting. Other failures reconnect with exponential backoff, 5 s doubling to a 60 s cap,
   reset after a successful connect.

## Assumptions
- Silent renew stays off in the config: until the IdP issues refresh tokens (or a silent-renew page exists),
  `forceRefreshSession()` is expected to fail, so in practice a 401 sends the user to sign in. Once the IdP supports
  refresh tokens, turning on `useRefreshToken` makes the refresh path work with no code change.
- The sign-in page does not return the user to the page they were on (no return URL); unsaved editor text is still
  lost on expiry. Follow-up if needed.

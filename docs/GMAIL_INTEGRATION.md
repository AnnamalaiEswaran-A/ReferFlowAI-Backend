# Gmail OAuth 2.0 & Synchronization Guide

## 1. Minimum OAuth 2.0 Scopes
ReferFlow requests only the minimum scopes required for outreach and thread tracking:
- `https://www.googleapis.com/auth/gmail.send`
- `https://www.googleapis.com/auth/gmail.readonly`
- `https://www.googleapis.com/auth/userinfo.email`

## 2. Google Cloud Setup
1. Create a Google Cloud project and enable the **Gmail API** and **Cloud Pub/Sub API**.
2. Configure OAuth Consent Screen and create an **OAuth 2.0 Client ID** (Web application).
3. Add authorized redirect URI:
   - Local Vite: `http://localhost:5173/settings?gmail_callback=1`
   - Docker/Prod: `https://your-domain.com/settings?gmail_callback=1`
4. Create a Pub/Sub topic (e.g., `projects/<project>/topics/referflow-gmail-events`), grant `gmail-api-push@system.gserviceaccount.com` the **Pub/Sub Publisher** role, and create a push subscription pointing to:
   `https://your-api-domain.com/api/email/pubsub/webhook?token=<GMAIL_PUBSUB_WEBHOOK_TOKEN>`

## 3. Token Security
- Access and refresh tokens are encrypted before database storage using ASP.NET Core `IDataProtectionProvider` (`TokenEncryptionService`).
- Plaintext tokens are never returned in API responses or exposed to the frontend.
- When `TokenExpiresAt` approaches expiry, `GmailIntegrationService` refreshes the access token using the encrypted refresh token; if revoked, the account enters `AuthExpired` and triggers an `EmailAuthExpired` notification.

## 4. Idempotent Synchronization & Thread Matching
- **Push + Fallback**: Pub/Sub webhook triggers `IBackgroundJobScheduler.EnqueueEmailSync(accountId)`. In addition, `PeriodicSyncHostedService` runs every 5 minutes as a fallback.
- **Deduplication**: `EmailMessages` enforces a unique index on `(EmailAccountId, ProviderMessageId)`. Repeated webhooks or retries never duplicate messages.
- **Matching Rules** (`EmailThreadMatchingService`):
  1. Match by `ProviderThreadId`.
  2. Match by `In-Reply-To` header against stored `RfcMessageId`.
  3. If sent directly from Gmail, match only when the recipient/sender email maps unambiguously to a single application (or uniquely matches Job ID/Title in the subject).
  4. Otherwise, mark `IsUnmatched = true` (`Unmatched Conversations`) so users manually assign the thread without silent misattribution.
- **Safety**: Sending an email always requires explicit user action (`POST /api/email/send` or `POST /api/email/threads/{id}/reply`). Follow-ups are paused for review (`PausedForReview`) when a reply arrives.

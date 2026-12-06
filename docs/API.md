# ReferFlow REST API & SignalR Reference

Base URL: `http://localhost:5080` (OpenAPI spec at `/openapi/v1.json`, interactive UI at `/swagger`).
All protected endpoints require `Authorization: Bearer <jwt_token>`.

## Authentication (`/api/auth`)
- `POST /api/auth/register` — Register user (`email`, `password`, `fullName`), returns JWT & user summary.
- `POST /api/auth/login` — Authenticate user, returns JWT & user summary.
- `POST /api/auth/logout` — Authenticated logout acknowledgment.
- `POST /api/auth/forgot-password` — Issues password reset token.
- `POST /api/auth/reset-password` — Resets password with valid token.
- `GET /api/auth/me` — Returns authenticated user summary.

## Profile & Resumes (`/api/profile`, `/api/resumes`)
- `GET /api/profile` — Get user profile.
- `PUT /api/profile` — Create/update onboarding and professional profile.
- `GET /api/resumes` — List resumes and all versions.
- `POST /api/resumes` — Multipart form upload (`file`, `title`, `resumeId?`, `setAsDefault`), parses text & skills.
- `PUT /api/resumes/versions/{versionId}` — Edit extracted resume text/skills/summary.
- `POST /api/resumes/{id}/default` — Set default resume.
- `DELETE /api/resumes/{id}` — Soft-delete resume.
- `GET /api/resumes/versions/{versionId}/download` — Download stored resume file.

## Jobs (`/api/jobs`)
- `GET /api/jobs` — Paginated, searchable, filterable job list (`search`, `company`, `workMode`, `employmentType`, `page`, `pageSize`).
- `POST /api/jobs` — Create job manually with duplicate detection (`ExternalJobId` per company & exact `JobUrl`).
- `GET /api/jobs/{id}` — Get job details.
- `PUT /api/jobs/{id}` — Update job.
- `DELETE /api/jobs/{id}` — Soft-delete job.
- `POST /api/jobs/import` — Import job via `JobUrl` or `JobId` with fallback review draft.

## Applications (`/api/applications`)
- `GET /api/applications` — Paginated, sortable, filterable applications (`search`, `status`, `company`, `sortBy`, `sortDesc`).
- `POST /api/applications` — Create application for an existing job.
- `GET /api/applications/{id}` — Full application workspace (job, contacts, status timeline, threads, follow-ups, notes).
- `PUT /api/applications/{id}/status` — Transition application status & record `ApplicationStatusHistory`.
- `GET /api/applications/{id}/timeline` — Status history timeline.
- `POST /api/applications/{id}/contacts` — Attach a contact to an application.
- `PUT /api/applications/{id}/contacts/{contactId}` — Update contact-level outreach status independently.
- `POST /api/applications/notes` — Add note.

## Contacts (`/api/contacts`)
- `GET /api/contacts` — Paginated, filterable contacts (`search`, `company`, `relationshipType`).
- `POST /api/contacts` — Create contact (prevents duplicate email per user).
- `PUT /api/contacts/{id}` — Update contact.
- `DELETE /api/contacts/{id}` — Soft-delete contact.

## Email & Synchronization (`/api/email`)
- `GET /api/email/accounts` — List connected email accounts.
- `GET /api/email/accounts/auth-url` — Build Google OAuth 2.0 consent URL.
- `POST /api/email/accounts/connect` — Exchange OAuth code (or connect dev sandbox email).
- `DELETE /api/email/accounts/{id}` — Disconnect account & wipe stored tokens.
- `POST /api/email/send` — Explicitly send outreach email through Gmail, store thread/message IDs, enforce duplicate outreach guard, optionally schedule follow-up.
- `GET /api/email/threads` — List threads (`unmatchedOnly`, `importantOnly`, `applicationId`, `search`).
- `GET /api/email/threads/{id}` — Full chronological conversation with attachments & Gmail link.
- `POST /api/email/threads/{id}/reply` — Reply on existing thread.
- `POST /api/email/threads/{id}/match` — Manually link an Unmatched Conversation to an application & contact.
- `PATCH /api/email/threads/{id}` — Update internal notes or importance flag.
- `POST /api/email/sync` — Trigger immediate idempotent Gmail sync for user's accounts.
- `POST /api/email/pubsub/webhook` — Google Cloud Pub/Sub push endpoint (`?token=...`).

## AI (`/api/ai`)
- `POST /api/ai/generate-email` — Grounded referral/outreach email generation or section regeneration.
- `POST /api/ai/generate-reply` — Generate reply from thread conversation context.
- `POST /api/ai/analyze-job` — Compare job skills against profile & resume.
- `POST /api/ai/drafts` — Persist edited AI draft.

## Follow-ups, Analytics & Notifications
- `GET /api/followups`, `POST /api/followups`, `PUT /api/followups/{id}`, `POST /api/followups/{id}/snooze`, `POST /api/followups/{id}/complete`
- `GET /api/analytics/dashboard`, `GET /api/analytics/outreach`
- `GET /api/notifications`, `POST /api/notifications/{id}/read`, `POST /api/notifications/read-all`
- SignalR Hub: `/hubs/notifications` (emits `NotificationReceived` to authenticated user group).

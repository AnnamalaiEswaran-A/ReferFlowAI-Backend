# ReferFlow — Product Architecture, Database Design & Implementation Plan

## 1. System Architecture Overview

ReferFlow is structured as two independently deployable applications following **Clean Architecture** on the backend and a feature-modular **React + TypeScript + Vite** SPA on the frontend.

```
referflow/
├── backend/
│   ├── ReferFlow.sln
│   ├── src/
│   │   ├── ReferFlow.Domain/           # Entities, Enums, Value Objects, Domain Exceptions
│   │   ├── ReferFlow.Application/      # DTOs, Validators (FluentValidation), Service Interfaces & Services
│   │   ├── ReferFlow.Infrastructure/   # EF Core DbContext, Migrations, Gmail API, Pub/Sub, LLM, Hangfire, Storage, Identity/JWT
│   │   └── ReferFlow.Api/              # Controllers, SignalR Hubs, Middleware, Swagger, DI composition
│   └── tests/
│       ├── ReferFlow.UnitTests/        # Domain, Matching, AI prompt/guardrail, Follow-up, Analytics tests
│       └── ReferFlow.IntegrationTests/ # WebApplicationFactory API & user-isolation tests
├── frontend/
│   ├── src/
│   │   ├── api/                        # Typed Axios/Fetch client + TanStack Query hooks
│   │   ├── components/                 # Reusable UI primitives (shadcn/ui style) & domain widgets
│   │   ├── contexts/                   # AuthContext, ThemeContext, SignalR notification listener
│   │   ├── layouts/                    # Persistent sidebar shell, responsive mobile drawer, topbar
│   │   ├── pages/                      # Dashboard, Jobs, Applications, Contacts, Inbox, FollowUps, Analytics, Profile, Settings, Auth
│   │   └── types/                      # Shared TypeScript interfaces matching API DTOs
├── docs/
│   ├── ARCHITECTURE.md
│   ├── API.md
│   ├── GMAIL_INTEGRATION.md
│   └── DEPLOYMENT.md
├── docker-compose.yml
├── .env.example
└── README.md
```

### Key Architectural Decisions

1. **Clean Architecture & Dependency Inversion**
   - `Domain` has zero external dependencies.
   - `Application` depends only on `Domain`, `FluentValidation`, and `Microsoft.Extensions.*` abstractions (`IEmailProviderClient`, `IAiProviderClient`, `IFileStorageService`, `IApplicationDbContext`, `INotificationBroadcaster`).
   - `Infrastructure` implements EF Core (`PostgreSQL` via Npgsql, plus optional `Sqlite` local-dev fallback when Docker/Postgres is unavailable), ASP.NET Core Identity + JWT Bearer auth, Data Protection API encryption for OAuth refresh/access tokens, Google Gmail REST API v1 + Pub/Sub webhook handler, configurable OpenAI-compatible LLM client (with deterministic template fallback when no API key is configured in dev), Hangfire background job server, and local/Azure Blob Storage abstraction.
   - `Api` exposes versioned REST endpoints (`/api/...` and `/api/v1/...`), SignalR hub (`/hubs/notifications`), global `ProblemDetails` exception middleware, rate limiting, and OpenAPI/Swagger documentation.

2. **Strict User Isolation**
   - Every tenant-owned entity carries `UserId` (UUID).
   - `ICurrentUserService` resolves the authenticated user's UUID from JWT claims (`ClaimTypes.NameIdentifier`).
   - Every query and command filters by `UserId` and rejects cross-user access with `404`/`403`.

3. **Email Thread Lifecycle & Matching Integrity**
   - Outgoing emails persist `ApplicationId`, `JobId`, `ContactId`, `EmailAccountId`, `ProviderThreadId`, and `ProviderMessageId` atomically.
   - Synced incoming/outgoing Gmail messages are deduplicated via unique constraint `(EmailAccountId, ProviderMessageId)`.
   - `EmailThreadMatchingService` matches messages in order of confidence:
     1. Exact `ProviderThreadId` match on `EmailThreads` for that `EmailAccountId`.
     2. `In-Reply-To` / `References` header match against stored `RfcMessageId` / `ProviderMessageId`.
     3. Unambiguous single-application match on `(UserId, ContactEmail)` + subject reference tag if unambiguous.
     4. Otherwise, stored with `IsUnmatched = true` (`ApplicationId = null`) and surfaced in **Unmatched Conversations** — never silently attached to the wrong job.

4. **Security & AI Guardrails**
   - OAuth tokens are encrypted at rest using ASP.NET Core `IDataProtector` before saving to `EmailAccounts`.
   - Emails are **never** auto-sent by background jobs or AI; sending requires an explicit user POST to `/api/email/send` or `/api/email/threads/{id}/reply`.
   - AI prompts include only verified `UserProfile`, selected `ResumeVersion` parsed text, `Job`, `Contact`, and thread history, with explicit system instructions forbidding fabrication of skills/experience.

---

## 2. Database Relationship Design (PostgreSQL, UUID PKs, UTC Timestamps)

### Core Entities & Relationships

- **Users** (`Id: uuid PK`, `Email`, `PasswordHash`, `FullName`, `OnboardingCompleted`, `CreatedAt`, `UpdatedAt`)
  - 1:1 -> **UserProfiles** (`UserId FK`, `FullName`, `Headline`, `CurrentDesignation`, `TotalExperienceYears`, `CurrentCompany`, `TechnicalSkills[]`, `PreferredRoles[]`, `PreferredLocations[]`, `ContactEmail`, `DefaultFollowUpIntervalDays`, `TimeZoneId`)
  - 1:N -> **Resumes** (`UserId FK`, `Title`, `IsDefault`, `CreatedAt`, `IsDeleted`)
    - 1:N -> **ResumeVersions** (`ResumeId FK`, `VersionNumber`, `FileName`, `ContentType`, `FileSizeBytes`, `StoragePath`, `ExtractedText`, `ParsedSkillsJson`, `ParsedSummary`, `IsActive`, `CreatedAt`)
  - 1:N -> **Companies** (`UserId FK`, `Name`, `NormalizedName`, `Website`, `CareersUrl`, `Industry`)
  - 1:N -> **Jobs** (`UserId FK`, `CompanyId FK`, `CompanyName`, `Title`, `ExternalJobId`, `JobPlatform`, `JobUrl`, `CareersUrl`, `Description`, `RequiredSkills[]`, `ExperienceRequirement`, `Location`, `WorkMode`, `EmploymentType`, `SalaryRange`, `ApplicationDeadline`, `Notes`, `SourceMethod`, `IsDeleted`, `CreatedAt`, `UpdatedAt`)
    - Note: Multiple jobs per company are explicitly supported; duplicate checks key on `(UserId, NormalizedCompanyName, ExternalJobId)` or `(UserId, JobUrl)` rather than company alone.
  - 1:N -> **Applications** (`UserId FK`, `JobId FK`, `Status`, `AppliedAt`, `LastActivityAt`, `NextFollowUpAt`, `Notes`, `IsDeleted`, `CreatedAt`, `UpdatedAt`)
    - 1:N -> **ApplicationStatusHistory** (`ApplicationId FK`, `FromStatus`, `ToStatus`, `ChangedByUserId`, `Reason`, `ChangedAt`)
    - 1:N -> **ApplicationContacts** (`ApplicationId FK`, `ContactId FK`, `OutreachStatus`, `LastContactedAt`, `LastRepliedAt`, `Notes`; unique index on `(ApplicationId, ContactId)`)
  - 1:N -> **Contacts** (`UserId FK`, `CompanyId FK?`, `Name`, `Email`, `CompanyName`, `Designation`, `LinkedInUrl`, `Source`, `RelationshipType`, `Notes`, `IsDeleted`, `CreatedAt`, `UpdatedAt`)
  - 1:N -> **EmailAccounts** (`UserId FK`, `Provider`, `EmailAddress`, `DisplayName`, `EncryptedAccessToken`, `EncryptedRefreshToken`, `TokenExpiresAt`, `Scopes`, `LastHistoryId`, `WatchExpiration`, `SyncStatus`, `LastSyncedAt`, `LastSyncError`, `IsActive`)
    - 1:N -> **EmailThreads** (`UserId FK`, `EmailAccountId FK`, `ApplicationId FK?`, `JobId FK?`, `ContactId FK?`, `ProviderThreadId`, `Subject`, `Status`, `IsImportant`, `IsUnmatched`, `LastMessageAt`, `InternalNotes`)
      - 1:N -> **EmailMessages** (`EmailThreadId FK`, `EmailAccountId FK`, `ProviderMessageId`, `RfcMessageId`, `InReplyTo`, `Direction` [Outgoing/Incoming], `FromEmail`, `FromName`, `ToEmail`, `ToName`, `Subject`, `BodyText`, `BodyHtml`, `SentAt`, `ProviderStatus`, `HasAttachments`; unique index on `(EmailAccountId, ProviderMessageId)`)
        - 1:N -> **EmailAttachments** (`EmailMessageId FK`, `FileName`, `ContentType`, `SizeBytes`, `ProviderAttachmentId`, `StoragePath`)
  - 1:N -> **FollowUps** (`UserId FK`, `ApplicationId FK`, `ContactId FK?`, `EmailThreadId FK?`, `Title`, `Notes`, `DueAt`, `SnoozedUntil`, `Status` [Pending/Snoozed/Completed/Cancelled], `CompletedAt`, `IsAutoPausedOnReply`, `CreatedAt`)
  - 1:N -> **Notes** (`UserId FK`, `ApplicationId FK?`, `JobId FK?`, `ContactId FK?`, `EmailThreadId FK?`, `Content`, `CreatedAt`)
  - 1:N -> **Notifications** (`UserId FK`, `Type`, `Title`, `Message`, `EntityType`, `EntityId`, `IsRead`, `CreatedAt`)
  - 1:N -> **ActivityLogs** (`UserId FK`, `Action`, `EntityType`, `EntityId`, `MetadataJson`, `CreatedAt`)
  - 1:N -> **AIEmailGenerations** (`UserId FK`, `ApplicationId FK?`, `ContactId FK?`, `ResumeVersionId FK?`, `EmailType`, `Tone`, `PromptSummary`, `GeneratedSubject`, `GeneratedBody`, `ModelUsed`, `CreatedAt`)

---

## 3. Screen Structure & Navigation

Persistent Left Sidebar + Top Utility Bar (Search, Date Range / Theme Toggle, Notification Bell with live badge, User Avatar):

1. **Auth & Onboarding (`/login`, `/register`, `/forgot-password`, `/onboarding`)**
   - Clean SaaS auth cards + multi-step onboarding wizard (Profile -> Skills & Preferences -> Resume Upload & Extraction -> Gmail Connect).
2. **Dashboard (`/dashboard`)**
   - Date-range filter (`7d`, `30d`, `90d`, `All`), 10 KPI Stat Cards calculated from live DB records, Status Distribution chart, Monthly Outreach Activity bar/line chart, Response Rate Trends, Upcoming Follow-ups list, Recently Updated Applications, Recent Email Conversations.
3. **Jobs (`/jobs`, `/jobs/:id`)**
   - 3-tab Create Job modal/drawer: **Job URL** (auto-extract + fallback correction form), **Job ID** (platform + ID + careers URL lookup), **Manual Entry** (full validated form with duplicate warning).
   - Job detail view with description, skills, linked applications, contacts, notes, and quick "Start Outreach" action.
4. **Applications (`/applications`, `/applications/:id`)**
   - Toggle between **Table View** (sortable, paginated, searchable, filterable) and **Kanban Board** (12 configurable workflow columns).
   - Application Detail workspace: Status history timeline, linked Referral Contacts (with per-contact outreach statuses), Email Threads, Notes, Follow-ups, and AI Composer trigger.
5. **Contacts (`/contacts`)**
   - Searchable, filterable directory by relationship type & company, duplicate outreach guard per job, quick email composer launch.
6. **Email Inbox & Composer (`/inbox`)**
   - Connected Gmail accounts status bar + "Sync Now" + "Connect Gmail".
   - Split view: Thread list (`All`, `Matched`, `Unmatched Conversations`, `Important`) + chronological Conversation Thread viewer (sender, recipient, timestamp, attachments, Gmail thread link, internal notes, Reply & AI Reply generator, Match-to-Application modal for unmatched threads).
   - Slide-over / modal **AI Email Composer** (job, contact, resume version, email type, tone, regenerate sections, live preview, save draft, send via Gmail).
7. **Follow-ups (`/follow-ups`)**
   - Overdue, Due Today, Upcoming, and Completed/Cancelled tabs; Snooze, Complete, Edit Date, and "Draft AI Follow-up" (opens composer pre-loaded—never auto-sends).
8. **Analytics (`/analytics`)**
   - Outreach volume, response rate, referral conversion, application conversion, company-wise activity, job source breakdown, contact relationship performance, interview & offer conversion with date/company/role/status filters.
9. **Resume & Profile (`/profile`)**
   - Professional profile editor + multi-resume & version uploader with extracted text preview/edit.
10. **Settings (`/settings`)**
    - Gmail account connections, default follow-up interval, timezone, dark/light theme, AI provider status, password/account preferences.

---

## 4. Phased Implementation Plan

- **Phase 1 (Core MVP — Implemented end-to-end now)**:
  - Solution & Clean Architecture projects (`Domain`, `Application`, `Infrastructure`, `Api`, `UnitTests`, `IntegrationTests`).
  - Full EF Core schema, PostgreSQL Npgsql migrations + local SQLite fallback option, and rich realistic seed data generator (toggleable via config, cleanly separated from production mode).
  - ASP.NET Core Identity + JWT authentication + User Profile + Resume upload & text extraction.
  - Jobs (Manual, URL metadata extraction with fallback, Job ID lookup, duplicate detection).
  - Applications (12 statuses, status history timeline, table + Kanban).
  - Contacts (multiple contacts per application, independent contact outreach status, duplicate outreach prevention).
  - AI Email Generation (OpenAI-compatible LLM integration + structured non-hallucinating prompt builder + deterministic template fallback + section regeneration + drafts).
  - Gmail OAuth 2.0 integration (encrypted token storage, send, thread sync, Pub/Sub webhook endpoint, Hangfire fallback periodic sync, idempotent thread matching + Unmatched Conversations).
  - Follow-ups (create, snooze, complete, auto-pause/review prompt on reply, AI follow-up draft).
  - Dashboard & Analytics (real DB aggregations, date filters), Notifications (DB + SignalR real-time push).
  - Complete React + TypeScript + Vite + Tailwind + shadcn/ui frontend integrated with live APIs.
  - Docker (`Dockerfile`s + `docker-compose.yml`), `.env.example`, Unit & Integration tests, API & Gmail & Deployment docs, and `README.md`.

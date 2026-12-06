# ReferFlow — AI-Powered Job Referral & Email Outreach Management Platform

ReferFlow is a production-structured full-stack SaaS platform built with **React + TypeScript + Vite + Tailwind CSS** and **ASP.NET Core + Clean Architecture + EF Core + PostgreSQL/SQLite**. It centralizes opportunity tracking, referral contact management, grounded AI email generation, Gmail OAuth 2.0 conversation synchronization, follow-up automation, and analytics.

## Core Capabilities

- **Authentication & Onboarding**: JWT Bearer auth, PBKDF2-SHA256 salted password hashing, forgot/reset password, multi-step onboarding, professional profile management, and multi-version resume upload with text & skill extraction.
- **Job Discovery & Duplicate Safety**: Create jobs via **Job URL** (schema.org/OpenGraph extraction + manual review fallback), **Job ID + Platform**, or **Manual Entry**. Supports multiple distinct roles per company while preventing duplicate `ExternalJobId` or `JobUrl` entries.
- **Contact & Application Tracking**: Manage multiple referral contacts per application with independent `ContactOutreachStatus` alongside 12 configurable `ApplicationStatus` workflow states (Table & Kanban views + full `ApplicationStatusHistory` timeline).
- **Grounded AI Email Composer**: Generates subject lines and personalized outreach emails using only verified user profile, resume, job description, and prior conversation context (configurable OpenAI-compatible LLM with deterministic fallback when no key is set). Supports section regeneration, 7 email types, 5 tones, resume attachments, and live preview.
- **Gmail OAuth 2.0 & Thread Matching**: Encrypted OAuth token storage, explicit email sending with `ProviderThreadId` and `ProviderMessageId` tracking, Google Cloud Pub/Sub push webhook + periodic fallback sync, strict idempotency, and an **Unmatched Conversations** queue so unmatched emails are never silently misattributed.
- **Follow-up Management & Real-Time Alerts**: Manual-authorization-only follow-ups, duplicate reminder prevention, automatic `PausedForReview` when a recipient replies, snooze/complete actions, and live **SignalR** notifications.
- **Dashboard & Analytics**: Live database-computed KPIs, status distribution, monthly outreach & response rate trends, company-wise activity, job source breakdown, and relationship response metrics.

## Architecture

- `backend/src/ReferFlow.Domain` — Pure entities, enums, domain exceptions.
- `backend/src/ReferFlow.Application` — DTOs, FluentValidation rules, service interfaces & business logic.
- `backend/src/ReferFlow.Infrastructure` — `ReferFlowDbContext`, PostgreSQL SQL migration (`Migrations/001_InitialPostgreSqlSchema.sql`), Gmail REST/PubSub client, LLM client, file storage, background sync, `DbSeeder`.
- `backend/src/ReferFlow.Api` — Thin REST controllers, SignalR `NotificationHub`, rate limiting, global exception middleware, OpenAPI/Swagger.
- `backend/tests/ReferFlow.UnitTests` & `backend/tests/ReferFlow.IntegrationTests` — Automated unit and end-to-end HTTP integration tests.
- `frontend/` — React 18, TypeScript, Vite, Tailwind CSS, TanStack Query, React Hook Form + Zod, Recharts, SignalR client.

## Documentation

- [Architecture & Database Schema](docs/ARCHITECTURE.md)
- [REST API & SignalR Reference](docs/API.md)
- [Gmail OAuth 2.0 & Pub/Sub Sync Guide](docs/GMAIL_INTEGRATION.md)
- [Local Development & Deployment Guide](docs/DEPLOYMENT.md)

## Quick Start

### Backend + Tests
```powershell
cd backend
dotnet test
dotnet run --project src/ReferFlow.Api --urls http://localhost:5080
```

### Frontend
```powershell
cd frontend
npm install
npm run dev
```
Open `http://localhost:5173` and create your account to begin onboarding.

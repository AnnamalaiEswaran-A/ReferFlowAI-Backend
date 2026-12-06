-- ReferFlow PostgreSQL Initial Schema Migration (UUID PKs, UTC Timestamps, Strict User Isolation)
CREATE EXTENSION IF NOT EXISTS "pgcrypto";

CREATE TABLE IF NOT EXISTS "Users" (
    "Id" uuid PRIMARY KEY,
    "Email" varchar(256) NOT NULL,
    "NormalizedEmail" varchar(256) NOT NULL UNIQUE,
    "FullName" varchar(150) NOT NULL,
    "PasswordHash" text NOT NULL,
    "EmailConfirmed" boolean NOT NULL DEFAULT true,
    "PasswordResetTokenHash" text NULL,
    "PasswordResetTokenExpiresAt" timestamptz NULL,
    "SecurityStamp" text NOT NULL,
    "CreatedAt" timestamptz NOT NULL DEFAULT (now() AT TIME ZONE 'utc'),
    "UpdatedAt" timestamptz NOT NULL DEFAULT (now() AT TIME ZONE 'utc')
);

CREATE TABLE IF NOT EXISTS "UserProfiles" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL UNIQUE REFERENCES "Users"("Id") ON DELETE CASCADE,
    "FullName" varchar(150) NOT NULL,
    "Headline" varchar(250) NOT NULL,
    "CurrentDesignation" varchar(150) NOT NULL,
    "TotalExperienceYears" numeric(5,2) NOT NULL DEFAULT 0,
    "CurrentCompany" varchar(150) NOT NULL DEFAULT '',
    "TechnicalSkills" jsonb NOT NULL DEFAULT '[]'::jsonb,
    "PreferredRoles" jsonb NOT NULL DEFAULT '[]'::jsonb,
    "PreferredLocations" jsonb NOT NULL DEFAULT '[]'::jsonb,
    "ContactEmail" varchar(256) NOT NULL,
    "LinkedInUrl" text NULL,
    "PortfolioUrl" text NULL,
    "DefaultFollowUpIntervalDays" int NOT NULL DEFAULT 4,
    "TimeZoneId" varchar(100) NOT NULL DEFAULT 'UTC',
    "OnboardingCompleted" boolean NOT NULL DEFAULT false,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS "Resumes" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL REFERENCES "Users"("Id") ON DELETE CASCADE,
    "Title" varchar(200) NOT NULL,
    "IsDefault" boolean NOT NULL DEFAULT false,
    "IsDeleted" boolean NOT NULL DEFAULT false,
    "DeletedAt" timestamptz NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_Resumes_UserId_IsDeleted" ON "Resumes"("UserId", "IsDeleted");

CREATE TABLE IF NOT EXISTS "ResumeVersions" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "ResumeId" uuid NOT NULL REFERENCES "Resumes"("Id") ON DELETE CASCADE,
    "VersionNumber" int NOT NULL,
    "FileName" varchar(255) NOT NULL,
    "ContentType" varchar(150) NOT NULL,
    "FileSizeBytes" bigint NOT NULL,
    "StoragePath" text NOT NULL,
    "ExtractedText" text NOT NULL DEFAULT '',
    "ExtractedSkills" jsonb NOT NULL DEFAULT '[]'::jsonb,
    "ExtractedSummary" text NULL,
    "IsActive" boolean NOT NULL DEFAULT true,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL,
    UNIQUE ("ResumeId", "VersionNumber")
);

CREATE TABLE IF NOT EXISTS "Companies" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL REFERENCES "Users"("Id") ON DELETE CASCADE,
    "Name" varchar(200) NOT NULL,
    "NormalizedName" varchar(200) NOT NULL,
    "Website" text NULL,
    "CareersUrl" text NULL,
    "Industry" varchar(150) NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL,
    UNIQUE ("UserId", "NormalizedName")
);

CREATE TABLE IF NOT EXISTS "Jobs" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL REFERENCES "Users"("Id") ON DELETE CASCADE,
    "CompanyId" uuid NOT NULL REFERENCES "Companies"("Id") ON DELETE RESTRICT,
    "CompanyName" varchar(200) NOT NULL,
    "Title" varchar(250) NOT NULL,
    "ExternalJobId" varchar(120) NULL,
    "JobPlatform" varchar(100) NULL,
    "JobUrl" text NULL,
    "CareersUrl" text NULL,
    "Description" text NOT NULL,
    "RequiredSkills" jsonb NOT NULL DEFAULT '[]'::jsonb,
    "ExperienceRequirement" varchar(120) NULL,
    "Location" varchar(200) NULL,
    "WorkMode" int NOT NULL DEFAULT 0,
    "EmploymentType" int NOT NULL DEFAULT 0,
    "SalaryRange" varchar(120) NULL,
    "ApplicationDeadline" timestamptz NULL,
    "PersonalNotes" text NULL,
    "SourceMethod" int NOT NULL DEFAULT 0,
    "IsDeleted" boolean NOT NULL DEFAULT false,
    "DeletedAt" timestamptz NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_Jobs_UserId_IsDeleted_UpdatedAt" ON "Jobs"("UserId", "IsDeleted", "UpdatedAt");

CREATE TABLE IF NOT EXISTS "Applications" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL REFERENCES "Users"("Id") ON DELETE CASCADE,
    "JobId" uuid NOT NULL REFERENCES "Jobs"("Id") ON DELETE CASCADE,
    "Status" int NOT NULL DEFAULT 0,
    "AppliedAt" timestamptz NULL,
    "LastActivityAt" timestamptz NOT NULL,
    "NextFollowUpAt" timestamptz NULL,
    "Notes" text NULL,
    "IsDeleted" boolean NOT NULL DEFAULT false,
    "DeletedAt" timestamptz NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_Applications_UserId_Status_IsDeleted" ON "Applications"("UserId", "Status", "IsDeleted");

CREATE TABLE IF NOT EXISTS "ApplicationStatusHistory" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "ApplicationId" uuid NOT NULL REFERENCES "Applications"("Id") ON DELETE CASCADE,
    "FromStatus" int NULL,
    "ToStatus" int NOT NULL,
    "Reason" text NULL,
    "ChangedAt" timestamptz NOT NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_ApplicationStatusHistory_ApplicationId_ChangedAt" ON "ApplicationStatusHistory"("ApplicationId", "ChangedAt");

CREATE TABLE IF NOT EXISTS "Contacts" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL REFERENCES "Users"("Id") ON DELETE CASCADE,
    "CompanyId" uuid NULL REFERENCES "Companies"("Id") ON DELETE SET NULL,
    "Name" varchar(150) NOT NULL,
    "Email" varchar(256) NOT NULL,
    "CompanyName" varchar(200) NOT NULL,
    "Designation" varchar(150) NULL,
    "LinkedInUrl" text NULL,
    "ContactSource" varchar(150) NULL,
    "RelationshipType" int NOT NULL DEFAULT 0,
    "Notes" text NULL,
    "IsDeleted" boolean NOT NULL DEFAULT false,
    "DeletedAt" timestamptz NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_Contacts_UserId_Email" ON "Contacts"("UserId", "Email");

CREATE TABLE IF NOT EXISTS "ApplicationContacts" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "ApplicationId" uuid NOT NULL REFERENCES "Applications"("Id") ON DELETE CASCADE,
    "ContactId" uuid NOT NULL REFERENCES "Contacts"("Id") ON DELETE CASCADE,
    "OutreachStatus" int NOT NULL DEFAULT 0,
    "LastContactedAt" timestamptz NULL,
    "LastRepliedAt" timestamptz NULL,
    "Notes" text NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL,
    UNIQUE ("ApplicationId", "ContactId")
);

CREATE TABLE IF NOT EXISTS "EmailAccounts" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL REFERENCES "Users"("Id") ON DELETE CASCADE,
    "Provider" int NOT NULL DEFAULT 0,
    "EmailAddress" varchar(256) NOT NULL,
    "DisplayName" varchar(150) NULL,
    "EncryptedAccessToken" text NOT NULL,
    "EncryptedRefreshToken" text NOT NULL,
    "TokenExpiresAt" timestamptz NULL,
    "Scopes" text NOT NULL,
    "LastHistoryId" varchar(100) NULL,
    "WatchExpiration" timestamptz NULL,
    "SyncStatus" int NOT NULL DEFAULT 0,
    "LastSyncedAt" timestamptz NULL,
    "LastSyncError" text NULL,
    "IsActive" boolean NOT NULL DEFAULT true,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL,
    UNIQUE ("UserId", "EmailAddress")
);

CREATE TABLE IF NOT EXISTS "EmailThreads" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "EmailAccountId" uuid NOT NULL REFERENCES "EmailAccounts"("Id") ON DELETE CASCADE,
    "ApplicationId" uuid NULL REFERENCES "Applications"("Id") ON DELETE SET NULL,
    "JobId" uuid NULL REFERENCES "Jobs"("Id") ON DELETE SET NULL,
    "ContactId" uuid NULL REFERENCES "Contacts"("Id") ON DELETE SET NULL,
    "ProviderThreadId" varchar(200) NOT NULL,
    "Subject" varchar(300) NOT NULL,
    "Status" int NOT NULL DEFAULT 0,
    "IsImportant" boolean NOT NULL DEFAULT false,
    "IsUnmatched" boolean NOT NULL DEFAULT false,
    "LastMessageAt" timestamptz NOT NULL,
    "InternalNotes" text NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL,
    UNIQUE ("EmailAccountId", "ProviderThreadId")
);
CREATE INDEX IF NOT EXISTS "IX_EmailThreads_UserId_IsUnmatched_LastMessageAt" ON "EmailThreads"("UserId", "IsUnmatched", "LastMessageAt");

CREATE TABLE IF NOT EXISTS "EmailMessages" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "EmailThreadId" uuid NOT NULL REFERENCES "EmailThreads"("Id") ON DELETE CASCADE,
    "EmailAccountId" uuid NOT NULL,
    "ProviderMessageId" varchar(200) NOT NULL,
    "RfcMessageId" varchar(300) NULL,
    "InReplyTo" varchar(300) NULL,
    "Direction" int NOT NULL,
    "FromEmail" varchar(256) NOT NULL,
    "FromName" varchar(150) NULL,
    "ToEmail" varchar(256) NOT NULL,
    "ToName" varchar(150) NULL,
    "Subject" varchar(300) NOT NULL,
    "BodyText" text NOT NULL,
    "BodyHtml" text NULL,
    "SentAt" timestamptz NOT NULL,
    "ProviderStatus" varchar(60) NOT NULL,
    "HasAttachments" boolean NOT NULL DEFAULT false,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL,
    UNIQUE ("EmailAccountId", "ProviderMessageId")
);

CREATE TABLE IF NOT EXISTS "EmailAttachments" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "EmailMessageId" uuid NOT NULL REFERENCES "EmailMessages"("Id") ON DELETE CASCADE,
    "FileName" varchar(255) NOT NULL,
    "ContentType" varchar(150) NOT NULL,
    "SizeBytes" bigint NOT NULL,
    "ProviderAttachmentId" text NULL,
    "StoragePath" text NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS "FollowUps" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "ApplicationId" uuid NOT NULL REFERENCES "Applications"("Id") ON DELETE CASCADE,
    "ContactId" uuid NULL REFERENCES "Contacts"("Id") ON DELETE SET NULL,
    "EmailThreadId" uuid NULL REFERENCES "EmailThreads"("Id") ON DELETE SET NULL,
    "Title" varchar(250) NOT NULL,
    "Notes" text NULL,
    "DueAt" timestamptz NOT NULL,
    "SnoozedUntil" timestamptz NULL,
    "Status" int NOT NULL DEFAULT 0,
    "CompletedAt" timestamptz NULL,
    "IsAutoPausedOnReply" boolean NOT NULL DEFAULT false,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_FollowUps_UserId_Status_DueAt" ON "FollowUps"("UserId", "Status", "DueAt");

CREATE TABLE IF NOT EXISTS "Notes" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "ApplicationId" uuid NULL,
    "JobId" uuid NULL,
    "ContactId" uuid NULL,
    "EmailThreadId" uuid NULL,
    "Content" text NOT NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS "Notifications" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "Type" int NOT NULL,
    "Title" varchar(250) NOT NULL,
    "Message" text NOT NULL,
    "EntityType" varchar(100) NULL,
    "EntityId" uuid NULL,
    "IsRead" boolean NOT NULL DEFAULT false,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_Notifications_UserId_IsRead_CreatedAt" ON "Notifications"("UserId", "IsRead", "CreatedAt");

CREATE TABLE IF NOT EXISTS "ActivityLogs" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "Action" varchar(120) NOT NULL,
    "EntityType" varchar(100) NOT NULL,
    "EntityId" uuid NULL,
    "MetadataJson" text NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS "AIEmailGenerations" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL,
    "ApplicationId" uuid NULL,
    "ContactId" uuid NULL,
    "ResumeVersionId" uuid NULL,
    "EmailType" int NOT NULL,
    "Tone" int NOT NULL,
    "PromptSummary" text NOT NULL,
    "GeneratedSubject" text NOT NULL,
    "GeneratedBody" text NOT NULL,
    "ModelUsed" varchar(100) NOT NULL,
    "IsDraftSaved" boolean NOT NULL DEFAULT false,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS "UserAiConfigs" (
    "Id" uuid PRIMARY KEY,
    "UserId" uuid NOT NULL UNIQUE REFERENCES "Users"("Id") ON DELETE CASCADE,
    "Provider" varchar(50) NOT NULL DEFAULT 'Gemini',
    "Model" varchar(120) NOT NULL DEFAULT 'gemini-2.0-flash',
    "BaseUrl" text NULL,
    "EncryptedApiKey" text NOT NULL DEFAULT '',
    "EnableWebJobSearch" boolean NOT NULL DEFAULT true,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);

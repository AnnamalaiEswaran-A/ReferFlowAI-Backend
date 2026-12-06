namespace ReferFlow.Domain.Enums;

public enum ApplicationStatus
{
    Draft = 0,
    OutreachSent = 1,
    AwaitingResponse = 2,
    Replied = 3,
    ReferralConfirmed = 4,
    Applied = 5,
    Assessment = 6,
    Interview = 7,
    Offer = 8,
    Rejected = 9,
    Withdrawn = 10,
    Closed = 11
}

public enum ContactRelationshipType
{
    Employee = 0,
    Recruiter = 1,
    HiringManager = 2,
    HR = 3,
    ReferralContact = 4,
    Other = 5
}

public enum ContactOutreachStatus
{
    NotContacted = 0,
    Drafted = 1,
    EmailSent = 2,
    AwaitingReply = 3,
    Replied = 4,
    Referred = 5,
    Declined = 6,
    NoResponse = 7,
    Bounced = 8
}

public enum JobSourceMethod
{
    Manual = 0,
    JobUrl = 1,
    JobId = 2
}

public enum WorkMode
{
    Unknown = 0,
    Remote = 1,
    Hybrid = 2,
    Onsite = 3
}

public enum EmploymentType
{
    FullTime = 0,
    PartTime = 1,
    Contract = 2,
    Internship = 3,
    Freelance = 4
}

public enum EmailProvider
{
    Gmail = 0,
    Outlook = 1
}

public enum EmailAccountSyncStatus
{
    Connected = 0,
    Syncing = 1,
    Error = 2,
    AuthExpired = 3,
    Disconnected = 4
}

public enum EmailDirection
{
    Outgoing = 0,
    Incoming = 1
}

public enum EmailThreadStatus
{
    Active = 0,
    AwaitingReply = 1,
    Replied = 2,
    Closed = 3,
    Unmatched = 4,
    Bounced = 5
}

public enum EmailType
{
    ReferralRequest = 0,
    ColdOutreach = 1,
    RecruiterOutreach = 2,
    EmployeeReferralRequest = 3,
    FollowUp = 4,
    ThankYou = 5,
    ApplicationStatusInquiry = 6
}

public enum EmailTone
{
    Professional = 0,
    Warm = 1,
    Concise = 2,
    Enthusiastic = 3,
    Formal = 4
}

public enum FollowUpStatus
{
    Pending = 0,
    Snoozed = 1,
    Completed = 2,
    Cancelled = 3,
    PausedForReview = 4
}

public enum NotificationType
{
    NewEmailReply = 0,
    FollowUpDue = 1,
    FollowUpOverdue = 2,
    ReferralConfirmed = 3,
    ApplicationStatusChange = 4,
    InterviewScheduled = 5,
    EmailSyncFailure = 6,
    EmailAuthExpired = 7,
    EmailBounced = 8
}

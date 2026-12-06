namespace ReferFlow.Domain.Exceptions;

public class DomainException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public DomainException(string message, string code = "DOMAIN_ERROR", int statusCode = 400)
        : base(message)
    {
        Code = code;
        StatusCode = statusCode;
    }
}

public class NotFoundException : DomainException
{
    public NotFoundException(string entityName, object key)
        : base($"{entityName} ({key}) was not found.", "NOT_FOUND", 404) { }
}

public class ConflictException : DomainException
{
    public ConflictException(string message, string code = "CONFLICT")
        : base(message, code, 409) { }
}

public class ForbiddenException : DomainException
{
    public ForbiddenException(string message = "You do not have access to this resource.")
        : base(message, "FORBIDDEN", 403) { }
}

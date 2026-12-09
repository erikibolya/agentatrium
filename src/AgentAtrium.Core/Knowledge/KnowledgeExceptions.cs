namespace AgentAtrium.Core.Knowledge;

/// <summary>Base class for a refused knowledge curation operation.</summary>
public class KnowledgeException : Exception
{
    public KnowledgeException(string message) : base(message)
    {
    }

    public KnowledgeException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>A field is missing, malformed, too long or inconsistent with the scope.</summary>
public sealed class KnowledgeValidationException : KnowledgeException
{
    public KnowledgeValidationException(string message) : base(message)
    {
    }
}

/// <summary>The body, title or a tag contains a credential, token or private address.</summary>
public sealed class KnowledgeSecretException : KnowledgeException
{
    public KnowledgeSecretException(string message) : base(message)
    {
    }
}

/// <summary>The actor may not perform this curation action for the entry's project.</summary>
public sealed class KnowledgeAccessDeniedException : KnowledgeException
{
    public KnowledgeAccessDeniedException(string message) : base(message)
    {
    }
}

/// <summary>The entry or project does not exist in the caller's scope.</summary>
public sealed class KnowledgeNotFoundException : KnowledgeException
{
    public KnowledgeNotFoundException(string message) : base(message)
    {
    }
}

/// <summary>The entry exists but is not in a state that allows the requested transition.</summary>
public sealed class KnowledgeConflictException : KnowledgeException
{
    public KnowledgeConflictException(string message) : base(message)
    {
    }
}

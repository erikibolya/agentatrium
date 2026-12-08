namespace AgentAtrium.Web.Services;

/// <summary>
/// A read request that cannot be satisfied from persisted state, such as an unknown project or an
/// invalid filter. The MCP layer translates it into a typed, human-readable tool error. It is not a
/// write failure: a read service never mutates the database.
/// </summary>
public sealed class AtriumReadException(string message) : Exception(message);

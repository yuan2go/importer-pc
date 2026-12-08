namespace Ipc.Application.Contracts;

// Alternatives are ORed. Within an alternative, each populated field and each
// keyword group must match. Terms in one group are literal, case-insensitive alternatives.
public sealed record SoftwareLogMatch
{
    public string[] Sources { get; init; } = [];
    public string[] EventCodes { get; init; } = [];
    public string[][] KeywordGroups { get; init; } = [];
}

public sealed record SoftwareLogQuery(DateTimeOffset From, DateTimeOffset ToExclusive, string Keyword = "", bool Regex = false, string Level = "", string Source = "")
{
    public string[] Levels { get; init; } = [];
    public string[] Sources { get; init; } = [];
    public string[] EventCodes { get; init; } = [];
    public string[] Keywords { get; init; } = [];
    public SoftwareLogMatch[] AnyOf { get; init; } = [];
    public bool KeyEvents { get; init; }
    public string[] KeyEventSources { get; init; } = [];
    public string? OperationId { get; init; }
}
public sealed record SoftwareLogLocation(string FileId, long Line, string Hash, string File = "");
public sealed record SoftwareLogEntry(SoftwareLogLocation Location, string Source, DateTimeOffset? At, string Level, string Text)
{
    public string? OperationId { get; init; }
    public string? EventCode { get; init; }
}
public sealed record SoftwareLogPage(string Selection, SoftwareLogEntry[] Entries, bool HasMore, string[] Notices);
public sealed record SoftwareLogContext(SoftwareLogEntry[] Entries, string[] Notices);

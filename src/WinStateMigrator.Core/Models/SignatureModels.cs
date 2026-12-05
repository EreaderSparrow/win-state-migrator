namespace WinStateMigrator.Core.Models;

public sealed class SignatureDatabase
{
    public GlobalIgnoreRules GlobalIgnore { get; init; } = new();
    public List<SignatureRule> Signatures { get; init; } = [];
}

public sealed class GlobalIgnoreRules
{
    public List<string> Directories { get; init; } = [];
    public List<string> BinaryExtensions { get; init; } = [];
}

public sealed class SignatureRule
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Category { get; init; } = "Other";
    public List<string> Paths { get; init; } = [];
    public List<string> IncludeGlobs { get; init; } = [];
    public List<string> ExcludeGlobs { get; init; } = [];
    public List<string> RegistryKeys { get; init; } = [];
    public List<string> RepathExtensions { get; init; } = [];
}

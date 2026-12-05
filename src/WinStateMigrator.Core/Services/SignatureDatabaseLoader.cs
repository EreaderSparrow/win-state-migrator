using System.Reflection;
using Tomlyn;
using Tomlyn.Model;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Loads signatures.toml from a custom path, portable app directory, or embedded fallback resource.
/// </summary>
public static class SignatureDatabaseLoader
{
    public const string EmbeddedResourceName = "WinStateMigrator.Core.DefaultSignatures.toml";

    public static SignatureDatabase Load(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
        {
            return ParseToml(File.ReadAllText(customPath));
        }

        var baseDir = AppContext.BaseDirectory;
        var candidatePaths = new[]
        {
            Path.Combine(baseDir, "config", "signatures.toml"),
            Path.Combine(baseDir, "signatures.toml")
        };

        foreach (var candidate in candidatePaths)
        {
            if (File.Exists(candidate))
            {
                return ParseToml(File.ReadAllText(candidate));
            }
        }

        return LoadEmbeddedDefault();
    }

    public static SignatureDatabase LoadEmbeddedDefault()
    {
        var assembly = typeof(SignatureDatabaseLoader).Assembly;
        using var stream = assembly.GetManifestResourceStream(EmbeddedResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{EmbeddedResourceName}' was not found.");
        using var reader = new StreamReader(stream);
        return ParseToml(reader.ReadToEnd());
    }

    public static SignatureDatabase ParseToml(string tomlContent)
    {
        var root = Toml.ToModel(tomlContent);
        var globalIgnore = new GlobalIgnoreRules();

        if (root.TryGetValue("global_ignore", out var globalObj) && globalObj is TomlTable globalTable)
        {
            globalIgnore = new GlobalIgnoreRules
            {
                Directories = ReadStringList(globalTable, "directories"),
                BinaryExtensions = ReadStringList(globalTable, "binary_extensions")
            };
        }

        var signatures = new List<SignatureRule>();
        if (root.TryGetValue("signatures", out var sigsObj) && sigsObj is TomlTableArray sigTables)
        {
            foreach (var table in sigTables)
            {
                signatures.Add(new SignatureRule
                {
                    Id = ReadString(table, "id"),
                    Name = ReadString(table, "name"),
                    Category = ReadString(table, "category", "Other"),
                    Paths = ReadStringList(table, "paths"),
                    IncludeGlobs = ReadStringList(table, "include_globs"),
                    ExcludeGlobs = ReadStringList(table, "exclude_globs"),
                    RegistryKeys = ReadStringList(table, "registry_keys"),
                    RepathExtensions = ReadStringList(table, "repath_extensions")
                });
            }
        }

        return new SignatureDatabase
        {
            GlobalIgnore = globalIgnore,
            Signatures = signatures
        };
    }

    private static string ReadString(TomlTable table, string key, string fallback = "") =>
        table.TryGetValue(key, out var val) && val is not null ? val.ToString() ?? fallback : fallback;

    private static List<string> ReadStringList(TomlTable table, string key)
    {
        var result = new List<string>();
        if (table.TryGetValue(key, out var raw) && raw is TomlArray array)
        {
            foreach (var item in array)
            {
                if (item is not null)
                {
                    var text = item.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        result.Add(text);
                    }
                }
            }
        }

        return result;
    }
}

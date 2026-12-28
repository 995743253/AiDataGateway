using System.Text.RegularExpressions;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Platform;

/// <summary>
/// Decides what an AI client may do with a platform operation. The default is <see cref="PlatformApiKind.Blocked"/>:
/// only the modeling domain is reachable, and inside it anything that is not recognisably a read counts as a write.
/// </summary>
public static partial class PlatformApiOperationClassifier
{
    private static readonly string[] ReadVerbs = ["Get", "Query", "Find", "Search", "Download", "Fetch", "List", "Read", "Lookup", "Describe"];

    private static readonly HashSet<string> WriteVerbs =
    [
        "Create", "Update", "Delete", "Remove", "Save", "Add", "Import", "Export", "Copy", "Sync", "Migrate", "Migration",
        "Approval", "UnApproval", "Approve", "UnApprove", "Reject", "Upload", "Generate", "Rebuild", "Configure", "Wizard",
        "Init", "Initialize", "Print", "PickUp", "Transfer", "Validate", "Test", "Prepare", "Refresh", "Clear", "Force",
        "Set", "Bind", "Unbind", "Enable", "Disable", "Reset", "Assign", "Publish", "Submit", "Execute", "Exec", "Send",
        "Push", "Apply", "Rename", "Move", "Merge", "Duplicate", "Clone", "Lock", "Unlock", "Start", "Stop", "Restart",
        "Run", "Cancel", "Revoke", "Grant", "Deny", "Login", "Logout", "Kick", "Rotate", "Issue", "Sign", "Encrypt",
        "Decrypt", "Commit", "Rollback", "Deploy", "Release", "Trigger", "Fire", "Notify"
    ];

    private static readonly HashSet<string> DestructiveVerbs = ["Delete", "Remove", "Clear", "Drop", "Truncate"];

    /// <summary>
    /// Reviewed exceptions: platform operations whose operationId starts with a write-looking word but whose
    /// documented behaviour is a pure read (system column values, ER diagram, pre-sync check, view SQL parameters).
    /// </summary>
    private static readonly HashSet<string> ReadExceptions =
        ["Table-InitNewData", "Table-GenerateERData", "Table-CheckTable", "View-GenerateViewParameters"];

    /// <summary>
    /// Reviewed exceptions on the write side: upload endpoints outside the modeling metadata tree that administrators
    /// may open for AI use. Only API metadata files are listed; plugin (DLL) uploads stay blocked.
    /// </summary>
    private static readonly HashSet<string> WriteExceptions = ["OnionApiManager-UploadApiV2"];

    /// <summary>
    /// Reviewed exceptions that stay blocked inside open domains: operations that execute or evaluate at run time
    /// (flows, formulas, test objects) or touch caches, as opposed to reading or changing metadata.
    /// </summary>
    private static readonly HashSet<string> BlockedOperations =
    [
        "BpFlow-Execute", "BpFlow-FormulaEvaluate", "BpFlow-TestDto", "BpFlow-ClearFormulaCache", "BpFlow-DeleteMemoryTypes"
    ];

    [GeneratedRegex(@"^/meta/(table|view|page|enumeration|domainmodel|glossary|action|coderule|modeling|bpflow)(/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModelingMetadataPath();

    [GeneratedRegex(@"^/meta/advance-ops/(findmetatypebatch|query4biz)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModelingSearchPath();

    [GeneratedRegex(@"^/open-api/table(/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableOpenApiPath();

    [GeneratedRegex(@"^/oapi-doc(/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApiDocPath();

    [GeneratedRegex(@"^/ai(/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AiPath();

    [GeneratedRegex(@"[A-Z]+(?![a-z])|[A-Z][a-z0-9]*|[a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex PascalCaseWord();

    public static PlatformApiKind Classify(string method, string path, string operationId)
    {
        if (BlockedOperations.Contains(operationId)) return PlatformApiKind.Blocked;
        if (WriteExceptions.Contains(operationId)) return PlatformApiKind.Write;
        if (!IsModelingPath(path)) return PlatformApiKind.Blocked;
        if (ReadExceptions.Contains(operationId)) return PlatformApiKind.Read;

        var words = SplitWords(operationId);
        if (words.Any(word => WriteVerbs.Contains(word))) return PlatformApiKind.Write;
        if (words.Length > 0 && ReadVerbs.Contains(words[0])) return PlatformApiKind.Read;
        return string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) ? PlatformApiKind.Read : PlatformApiKind.Write;
    }

    /// <summary>True for deletes and un-approvals, so the review UI can highlight them.</summary>
    public static bool IsDestructive(string method, string operationId) =>
        string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase) ||
        operationId.Contains("UnApproval", StringComparison.Ordinal) ||
        operationId.Contains("UnApprove", StringComparison.Ordinal) ||
        SplitWords(operationId).Any(word => DestructiveVerbs.Contains(word));

    private static bool IsModelingPath(string path) =>
        ModelingMetadataPath().IsMatch(path) ||
        ModelingSearchPath().IsMatch(path) ||
        TableOpenApiPath().IsMatch(path) ||
        ApiDocPath().IsMatch(path) ||
        AiPath().IsMatch(path);

    /// <summary>"Table-BatchDeleteTables" → ["Batch", "Delete", "Tables"]: the controller prefix is dropped, PascalCase words remain.</summary>
    private static string[] SplitWords(string operationId)
    {
        var separator = operationId.IndexOf('-');
        var methodName = separator >= 0 ? operationId[(separator + 1)..] : operationId;
        return PascalCaseWord().Matches(methodName).Select(match => match.Value).ToArray();
    }
}

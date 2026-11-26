using System.Text.RegularExpressions;

namespace ODataApi.FunctionApp.Security.Authorization;

/// <summary>
/// One grant from the <c>permissionAssignments</c> token claim, in the form
/// <c>&lt;system&gt;|&lt;scope&gt;|&lt;resourceId&gt;|&lt;permission&gt;</c>,
/// e.g. <c>Dataverse|Account|2057255E-9550-E511-80C6-0050569D45AE|contacts.read</c>.
/// </summary>
public sealed partial record PermissionAssignment(string System, string Scope, Guid ResourceId, string Permission)
{
    /// <summary>Claim name. Matched case-insensitively: the Entra claim mapping decides the final casing.</summary>
    public const string ClaimType = "permissionAssignments";

    /// <summary>Parses one claim value. Returns false for anything malformed; callers must treat that as no grant.</summary>
    public static bool TryParse(string? value, out PermissionAssignment? assignment)
    {
        assignment = null;
        var parts = value?.Split('|');
        if (parts is not { Length: 4 } ||
            !IsName(parts[0]) ||
            !IsName(parts[1]) ||
            !Guid.TryParse(parts[2], out var resourceId) ||
            resourceId == Guid.Empty ||
            !IsName(parts[3]))
        {
            return false;
        }

        assignment = new PermissionAssignment(parts[0], parts[1], resourceId, parts[3]);
        return true;
    }

    internal static bool IsName(string? value) => value is not null && NamePattern().IsMatch(value);

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex NamePattern();
}

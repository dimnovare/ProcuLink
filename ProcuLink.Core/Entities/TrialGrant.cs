using System.Security.Cryptography;
using System.Text;

namespace ProcuLink.Core.Entities;

/// <summary>
/// One free trial per person: a row per verified email address that has started a trial, kept as a hash only.
///
/// <para><b>Deliberately NOT organisation-scoped.</b> A grant must outlive the workspace it was given to, so
/// erasing that workspace does not hand its owner a second trial; <see cref="FirstOrgId"/> is a plain record,
/// not an <c>OrgId</c>, so the eraser's table walk never reaches it.</para>
/// </summary>
public class TrialGrant
{
    /// <summary>SHA-256 (lower-case hex) of the normalised address; see <see cref="HashOf"/>. Named Id so EF keys it by convention.</summary>
    public string Id { get; set; } = string.Empty;
    public Guid FirstOrgId { get; set; }
    public DateTime GrantedAt { get; set; }

    /// <summary>Lower-cased, with a "+tag" removed from the local part (dots and the domain kept), then hashed.</summary>
    public static string HashOf(string email)
    {
        var e = email.Trim().ToLowerInvariant();
        var at = e.LastIndexOf('@');
        var plus = at > 0 ? e.IndexOf('+', 0, at) : -1;
        if (plus >= 0) e = e[..plus] + e[at..];
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(e))).ToLowerInvariant();
    }
}

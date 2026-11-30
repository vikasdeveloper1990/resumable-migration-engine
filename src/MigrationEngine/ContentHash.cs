using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MigrationEngine;

/// <summary>
/// Content hashing: the engine's single source of truth for "has this item
/// changed?". SHA-256 over a canonical, culture-invariant rendering of every
/// content-bearing field, so the same item always hashes identically on any
/// machine, and any field change — including a pure re-stamp of ModifiedUtc —
/// produces a different hash.
/// </summary>
public static class ContentHash
{
    public static string Compute(MigrationItem item)
    {
        var canonical = string.Join('|',
            item.Id,
            item.Subject,
            item.Sender,
            item.Body,
            item.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
            item.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture));

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

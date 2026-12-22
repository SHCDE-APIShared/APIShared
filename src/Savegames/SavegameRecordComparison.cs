using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace APIShared.Savegames
{
    internal enum SavegameRecordState : byte { Absent = 0, Present = 1, Unreadable = 2 }
    internal enum SavegameMismatchPolicy { Advisory, RequireMatch, AutomaticRepair }

    /// <summary>SHA-256 of one declared record as stored in one player's copy of a save.</summary>
    internal sealed class SavegameRecordDigest
    {
        internal const int HashBytes = 32, MaximumHintLength = 1024;
        private const string ComparisonPrefix = "record-comparison-v1:";
        private static readonly byte[] NoHash = new byte[0];

        internal SavegameRecordDigest(string owner, string identifier, SavegameRecordState state, byte[] hash, string comparableHash = null, string beforeLoadHash = null)
        {
            Owner = owner; Identifier = identifier; State = state; Hash = hash ?? NoHash; ComparableHash = comparableHash; BeforeLoadHash = beforeLoadHash;
        }

        internal string Owner { get; }
        internal string Identifier { get; }
        internal SavegameRecordState State { get; }
        /// <summary>32 bytes when Present, otherwise empty.</summary>
        internal byte[] Hash { get; }
        internal string ComparableHash { get; }
        private string BeforeLoadHash { get; }

        internal bool IsCorrectedEquivalentTo(SavegameRecordDigest other) =>
            other != null && State != SavegameRecordState.Unreadable && other.State != SavegameRecordState.Unreadable &&
            Owner == other.Owner && ComparableHash != null && ComparableHash == other.ComparableHash &&
            (BeforeLoadHash ?? ComparableHash) != (other.BeforeLoadHash ?? other.ComparableHash) &&
            !SameRawData(other);

        private bool SameRawData(SavegameRecordDigest other) =>
            State == other.State && Hash.SequenceEqual(other.Hash);

        internal bool SameStoredData(SavegameRecordDigest other) =>
            State != SavegameRecordState.Unreadable && other.State != SavegameRecordState.Unreadable &&
            (SameRawData(other) ||
                Owner == other.Owner && ComparableHash != null && ComparableHash == other.ComparableHash);

        // read returns the stored entry bytes or null when the save has none; an exception marks the
        // record unreadable without stopping the other records.
        internal static List<SavegameRecordDigest> Capture(IEnumerable<KeyValuePair<string, string>> declared,
            Func<string, byte[]> read, Func<KeyValuePair<string, string>, byte[], byte[]> normalize = null,
            Func<KeyValuePair<string, string>, byte[], (byte[] Effective, byte[] BeforeLoad)> normalizeForLoad = null)
        {
            var result = new List<SavegameRecordDigest>();
            using (var sha = SHA256.Create())
                foreach (KeyValuePair<string, string> record in declared)
                {
                    byte[] stored;
                    try { stored = read(record.Value); }
                    catch { result.Add(new SavegameRecordDigest(record.Key, record.Value, SavegameRecordState.Unreadable, null)); continue; }
                    var load = normalizeForLoad?.Invoke(record, stored) ?? default;
                    byte[] comparable = load.Effective ?? normalize?.Invoke(record, stored);
                    result.Add(new SavegameRecordDigest(record.Key, record.Value,
                        stored == null ? SavegameRecordState.Absent : SavegameRecordState.Present,
                        stored == null ? null : sha.ComputeHash(stored),
                        comparable == null ? null : Sha256Hex.Format(sha.ComputeHash(comparable)),
                        load.BeforeLoad == null ? null : Sha256Hex.Format(sha.ComputeHash(load.BeforeLoad))));
                }
            return result;
        }

        // The reason field of proposals and acknowledgements was unused in protocol 2.
        // Keep the original digests in their existing fields for older peers.
        internal static string ComparisonHint(IReadOnlyList<SavegameRecordDigest> records)
        {
            if (records == null) return null;
            var hint = new StringBuilder(ComparisonPrefix);
            foreach (var record in records.Where(item => item.ComparableHash != null)
                .OrderByDescending(item => item.BeforeLoadHash != null))
            {
                string value = record.Identifier + "=" + record.ComparableHash;
                // The suffix is not a valid Windows archive identifier. Protocol-2 readers
                // which only know the effective hash safely ignore this additional entry.
                if (record.BeforeLoadHash != null) value += ";" + record.Identifier + "|=" + record.BeforeLoadHash;
                int separator = hint.Length == ComparisonPrefix.Length ? 0 : 1;
                if (hint.Length + separator + value.Length > MaximumHintLength) continue;
                if (separator != 0) hint.Append(';');
                hint.Append(value);
            }
            return hint.Length == ComparisonPrefix.Length ? null : hint.ToString();
        }

        internal static IReadOnlyList<SavegameRecordDigest> WithComparisonHint(
            IReadOnlyList<SavegameRecordDigest> records, string hint)
        {
            if (records == null || hint == null || !hint.StartsWith(ComparisonPrefix, StringComparison.Ordinal))
                return records;
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in hint.Substring(ComparisonPrefix.Length).Split(';'))
            {
                int separator = entry.IndexOf('=');
                if (separator <= 0 || entry.Length - separator != 65) return records;
                string hash = entry.Substring(separator + 1);
                if (hash.Any(c => !(c >= '0' && c <= '9' || c >= 'A' && c <= 'F'))) return records;
                string id = entry.Substring(0, separator);
                if (hashes.ContainsKey(id)) return records;
                hashes.Add(id, hash);
            }
            return records.Select(record => record?.Identifier != null && hashes.TryGetValue(record.Identifier, out string hash)
                ? new SavegameRecordDigest(record.Owner, record.Identifier, record.State, record.Hash, hash,
                    hashes.TryGetValue(record.Identifier + "|", out string beforeLoad) ? beforeLoad : null) : record).ToArray();
        }
    }

    // The comparison boundary of multiplayer save loading: the stored bytes of explicitly declared
    // simulation-relevant records in each player's own copy of the selected save. Settings, in-memory
    // state of an earlier mission and undeclared records are not part of it. Known equivalent
    // representations can share a comparison hash; this comparison never mutates the selected file.
    internal static class SavegameRecordComparison
    {
        internal const int MaximumRecords = 64;
        internal const int MaximumOwnerLength = 256;
        internal const int MaximumIdentifierLength = 200;
        private const int ListedDifferences = 3;

        internal static bool IsValid(IReadOnlyList<SavegameRecordDigest> records)
        {
            if (records == null || records.Count > MaximumRecords) return false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SavegameRecordDigest record in records)
            {
                if (record == null || string.IsNullOrWhiteSpace(record.Owner) || record.Owner.Length > MaximumOwnerLength ||
                    string.IsNullOrWhiteSpace(record.Identifier) || record.Identifier.Length > MaximumIdentifierLength ||
                    !seen.Add(record.Identifier) || record.State > SavegameRecordState.Unreadable ||
                    record.Hash.Length != (record.State == SavegameRecordState.Present ? SavegameRecordDigest.HashBytes : 0))
                    return false;
            }
            return true;
        }

        /// <summary>Null when every declared record matches; otherwise an explanation naming the player,
        /// mod and record. Identifiers are compared ignoring case, as the Extender's archive names are.</summary>
        internal static string Describe(IReadOnlyList<SavegameRecordDigest> host, IReadOnlyList<SavegameRecordDigest> peer, string peerName,
            List<string> logDetails = null,
            Action<SavegameRecordDigest, SavegameRecordDigest, string> onDifference = null, bool compareOwners = false)
        {
            var hostById = host.ToDictionary(x => x.Identifier, StringComparer.OrdinalIgnoreCase);
            var peerById = peer.ToDictionary(x => x.Identifier, StringComparer.OrdinalIgnoreCase);
            var differences = new List<string>();
            foreach (string id in hostById.Keys.Union(peerById.Keys, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                hostById.TryGetValue(id, out SavegameRecordDigest h);
                peerById.TryGetValue(id, out SavegameRecordDigest p);
                string record = "record '" + id + "' of mod '" + (h ?? p).Owner + "'";
                string difference =
                    p == null ? record + " is declared by the host but not by " + peerName :
                    h == null ? record + " is declared by " + peerName + " but not by the host" :
                    compareOwners && h.Owner != p.Owner ? record + " has a different owner on " + peerName :
                    h.SameStoredData(p) && !(compareOwners && h.IsCorrectedEquivalentTo(p)) ? null :
                    h.State == SavegameRecordState.Unreadable ? record + " cannot be read from the host's save" :
                    p.State == SavegameRecordState.Unreadable ? record + " cannot be read from " + peerName + "'s save" :
                    h.State == SavegameRecordState.Absent ? record + " is missing from the host's save but present in " + peerName + "'s" :
                    p.State == SavegameRecordState.Absent ? record + " is in the host's save but missing from " + peerName + "'s" :
                    record + " differs between the host's save and " + peerName + "'s";
                if (difference == null) continue;
                differences.Add(difference);
                onDifference?.Invoke(h, p, difference);
                if (logDetails != null)
                    logDetails.Add(DescribePair(h, p));
            }
            if (differences.Count == 0) return null;
            var text = new StringBuilder("The players reported different saved simulation data for ");
            text.Append(string.Join("; ", differences.Take(ListedDifferences)));
            if (differences.Count > ListedDifferences) text.Append("; and ").Append(differences.Count - ListedDifferences).Append(" more");
            text.Append(". For a multiplayer save, each player should use their own file from the same save event.");
            return text.ToString();
        }

        internal static string DescribePair(SavegameRecordDigest host, SavegameRecordDigest peer)
        {
            var record = host ?? peer;
            return "record='" + record.Identifier + "' mod='" + record.Owner + "' hostState=" + DescribeState(host) +
                " hostRecordSha256=" + DescribeHash(host) + " peerState=" + DescribeState(peer) +
                " peerRecordSha256=" + DescribeHash(peer) + " peerOwner='" + (peer?.Owner ?? "unavailable") + "'";
        }

        private static string DescribeState(SavegameRecordDigest digest) => digest == null ? "Undeclared" : digest.State.ToString();

        private static string DescribeHash(SavegameRecordDigest digest) =>
            digest?.State == SavegameRecordState.Present ? Sha256Hex.Format(digest.Hash) : "unavailable";
    }
}

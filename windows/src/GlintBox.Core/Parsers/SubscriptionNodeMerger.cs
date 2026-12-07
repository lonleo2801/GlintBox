using System.Text.Json;
using System.Text.Json.Nodes;
using GlintBox.Core.Models;

namespace GlintBox.Core.Parsers;

public sealed class SubscriptionMergeResult
{
    public bool HasSubstantiveChanges { get; init; }
    public int AddedCount { get; init; }
    public int RemovedCount { get; init; }
    public int UpdatedCount { get; init; }
    public bool ActiveNodeReplaced { get; init; }
    public List<NodeProfile> MergedSubscriptionNodes { get; init; } = new();
}

public static class SubscriptionNodeMerger
{
    public static SubscriptionMergeResult MergeSubscriptionNodes(
        AppState state,
        string subscriptionId,
        IReadOnlyList<NodeProfile> fetchedNodes)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(fetchedNodes);

        var oldSubNodes = state.Nodes.Where(n => n.SubscriptionId == subscriptionId).ToList();
        var firstOldIndex = state.Nodes.FindIndex(n => n.SubscriptionId == subscriptionId);
        var oldActiveNode = state.Nodes.FirstOrDefault(n => n.Id == state.ActiveNodeId);

        var matchedOld = new NodeProfile?[fetchedNodes.Count];
        var claimedOldIds = new HashSet<string>(StringComparer.Ordinal);

        // Pass 1: exact match on Protocol + Server (case-insensitive) + Port + Name (exact)
        for (var i = 0; i < fetchedNodes.Count; i++)
        {
            var incoming = fetchedNodes[i];
            var exact = oldSubNodes.FirstOrDefault(old =>
                !claimedOldIds.Contains(old.Id) &&
                old.Protocol == incoming.Protocol &&
                old.Port == incoming.Port &&
                string.Equals(old.Server.Trim(), incoming.Server.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(old.Name.Trim(), incoming.Name.Trim(), StringComparison.Ordinal));

            if (exact is not null)
            {
                matchedOld[i] = exact;
                claimedOldIds.Add(exact.Id);
            }
        }

        // Pass 2: unique Name match among remaining unmatched nodes
        var remainingIncomingByName = Enumerable.Range(0, fetchedNodes.Count)
            .Where(i => matchedOld[i] is null)
            .Select(i => new { Index = i, Key = fetchedNodes[i].Name.Trim() })
            .Where(x => !string.IsNullOrEmpty(x.Key))
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Index, StringComparer.Ordinal);

        var remainingOldByName = oldSubNodes
            .Where(o => !claimedOldIds.Contains(o.Id))
            .Select(o => new { Node = o, Key = o.Name.Trim() })
            .Where(x => !string.IsNullOrEmpty(x.Key))
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Node, StringComparer.Ordinal);

        foreach (var kv in remainingIncomingByName)
        {
            if (remainingOldByName.TryGetValue(kv.Key, out var oldByName) && claimedOldIds.Add(oldByName.Id))
            {
                matchedOld[kv.Value] = oldByName;
            }
        }

        // Pass 3: unique Protocol + Server + Port match among remaining unmatched nodes
        var remainingIncomingByEndpoint = Enumerable.Range(0, fetchedNodes.Count)
            .Where(i => matchedOld[i] is null)
            .Select(i => new
            {
                Index = i,
                Key = (fetchedNodes[i].Protocol, Server: fetchedNodes[i].Server.Trim().ToUpperInvariant(), fetchedNodes[i].Port)
            })
            .Where(x => !string.IsNullOrEmpty(x.Key.Server))
            .GroupBy(x => x.Key)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Index);

        var remainingOldByEndpoint = oldSubNodes
            .Where(o => !claimedOldIds.Contains(o.Id))
            .Select(o => new
            {
                Node = o,
                Key = (o.Protocol, Server: o.Server.Trim().ToUpperInvariant(), o.Port)
            })
            .Where(x => !string.IsNullOrEmpty(x.Key.Server))
            .GroupBy(x => x.Key)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Node);

        foreach (var kv in remainingIncomingByEndpoint)
        {
            if (remainingOldByEndpoint.TryGetValue(kv.Key, out var oldByEp) && claimedOldIds.Add(oldByEp.Id))
            {
                matchedOld[kv.Value] = oldByEp;
            }
        }

        var addedCount = 0;
        var updatedCount = 0;
        var matchedCount = 0;
        var mergedList = new List<NodeProfile>(fetchedNodes.Count);

        for (var i = 0; i < fetchedNodes.Count; i++)
        {
            var incoming = fetchedNodes[i];
            incoming.SubscriptionId = subscriptionId;

            var oldNode = matchedOld[i];
            if (oldNode is not null)
            {
                matchedCount++;
                incoming.Id = oldNode.Id;
                incoming.IsStarred = oldNode.IsStarred;
                incoming.CreatedAt = oldNode.CreatedAt;
                incoming.LastLatencyMs = oldNode.LastLatencyMs;
                incoming.LastSpeedMbps = oldNode.LastSpeedMbps;
                incoming.LastTestedAt = oldNode.LastTestedAt;
                incoming.LastVerifiedExitIp = oldNode.LastVerifiedExitIp;
                incoming.LastIpPurityLabel = oldNode.LastIpPurityLabel;

                var oldHasValidRegion = !string.IsNullOrWhiteSpace(oldNode.RegionCode) &&
                                        !oldNode.RegionCode.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase);
                var sameEndpoint = oldNode.Port == incoming.Port &&
                                   string.Equals(oldNode.Server.Trim(), incoming.Server.Trim(), StringComparison.OrdinalIgnoreCase);
                var incomingMissingRegion = string.IsNullOrWhiteSpace(incoming.RegionCode) ||
                                            incoming.RegionCode.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase);

                if (oldHasValidRegion && (sameEndpoint || incomingMissingRegion))
                {
                    incoming.RegionCode = oldNode.RegionCode;
                    incoming.RegionDisplay = oldNode.RegionDisplay;
                }

                if (!AreConnectionParametersEqual(oldNode, incoming))
                {
                    updatedCount++;
                }
            }
            else
            {
                addedCount++;
            }

            mergedList.Add(incoming);
        }

        var removedCount = oldSubNodes.Count - matchedCount;
        var hasSubstantiveChanges = addedCount > 0 || removedCount > 0 || updatedCount > 0;

        state.Nodes.RemoveAll(n => n.SubscriptionId == subscriptionId);
        var insertAt = firstOldIndex >= 0 ? Math.Min(firstOldIndex, state.Nodes.Count) : state.Nodes.Count;
        state.Nodes.InsertRange(insertAt, mergedList);

        var activeStillExists = !string.IsNullOrWhiteSpace(state.ActiveNodeId) &&
                                state.Nodes.Any(n => n.Id == state.ActiveNodeId);
        var activeNodeReplaced = false;

        if (!activeStillExists)
        {
            if (state.Nodes.Count > 0)
            {
                var fallback = SelectFallbackActiveNode(state.Nodes, oldActiveNode?.RegionCode);
                state.ActiveNodeId = fallback.Id;
                activeNodeReplaced = oldActiveNode is not null;
            }
            else
            {
                state.ActiveNodeId = null;
                activeNodeReplaced = oldActiveNode is not null;
            }
        }

        return new SubscriptionMergeResult
        {
            HasSubstantiveChanges = hasSubstantiveChanges,
            AddedCount = addedCount,
            RemovedCount = removedCount,
            UpdatedCount = updatedCount,
            ActiveNodeReplaced = activeNodeReplaced,
            MergedSubscriptionNodes = mergedList
        };
    }

    private static NodeProfile SelectFallbackActiveNode(IReadOnlyList<NodeProfile> nodes, string? preferredRegionCode)
    {
        if (!string.IsNullOrWhiteSpace(preferredRegionCode) &&
            !preferredRegionCode.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase))
        {
            var sameRegion = nodes
                .Where(n => string.Equals(n.RegionCode, preferredRegionCode, StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n.LastLatencyMs is > 0 ? 0 : 1)
                .ThenBy(n => n.LastLatencyMs ?? int.MaxValue)
                .FirstOrDefault();

            if (sameRegion is not null)
            {
                return sameRegion;
            }
        }

        return nodes[0];
    }

    public static bool AreConnectionParametersEqual(NodeProfile? a, NodeProfile? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return string.Equals(a.Name, b.Name, StringComparison.Ordinal) &&
               a.Protocol == b.Protocol &&
               string.Equals(a.Server, b.Server, StringComparison.OrdinalIgnoreCase) &&
               a.Port == b.Port &&
               string.Equals(a.Uuid, b.Uuid, StringComparison.Ordinal) &&
               string.Equals(a.Password, b.Password, StringComparison.Ordinal) &&
               string.Equals(a.Username, b.Username, StringComparison.Ordinal) &&
               string.Equals(a.Method, b.Method, StringComparison.Ordinal) &&
               string.Equals(a.Flow, b.Flow, StringComparison.Ordinal) &&
               a.AlterId == b.AlterId &&
               string.Equals(a.PacketEncoding, b.PacketEncoding, StringComparison.Ordinal) &&
               a.UpMbps == b.UpMbps &&
               a.DownMbps == b.DownMbps &&
               string.Equals(a.ObfsType, b.ObfsType, StringComparison.Ordinal) &&
               string.Equals(a.ObfsPassword, b.ObfsPassword, StringComparison.Ordinal) &&
               string.Equals(a.CongestionControl, b.CongestionControl, StringComparison.Ordinal) &&
               string.Equals(a.UdpRelayMode, b.UdpRelayMode, StringComparison.Ordinal) &&
               AreTransportEqual(a.Transport, b.Transport) &&
               AreTlsEqual(a.Tls, b.Tls) &&
               AreWireGuardEqual(a.WireGuard, b.WireGuard) &&
               AreExtraFieldsEqual(a.ExtraFields, b.ExtraFields);
    }

    private static bool AreTransportEqual(TransportOptions? a, TransportOptions? b)
    {
        a ??= new TransportOptions();
        b ??= new TransportOptions();

        return string.Equals(a.Network, b.Network, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.Path, b.Path, StringComparison.Ordinal) &&
               string.Equals(a.ServiceName, b.ServiceName, StringComparison.Ordinal) &&
               AreDictionariesEqual(a.Headers, b.Headers);
    }

    private static bool AreTlsEqual(TlsOptions? a, TlsOptions? b)
    {
        a ??= new TlsOptions();
        b ??= new TlsOptions();

        return a.Enabled == b.Enabled &&
               string.Equals(a.ServerName, b.ServerName, StringComparison.OrdinalIgnoreCase) &&
               a.Insecure == b.Insecure &&
               AreStringSequencesEqual(a.Alpn, b.Alpn, StringComparer.Ordinal) &&
               string.Equals(a.Fingerprint, b.Fingerprint, StringComparison.Ordinal) &&
               a.RealityEnabled == b.RealityEnabled &&
               string.Equals(a.RealityPublicKey, b.RealityPublicKey, StringComparison.Ordinal) &&
               string.Equals(a.RealityShortId, b.RealityShortId, StringComparison.Ordinal);
    }

    private static bool AreWireGuardEqual(WireGuardOptions? a, WireGuardOptions? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return string.Equals(a.PrivateKey, b.PrivateKey, StringComparison.Ordinal) &&
               string.Equals(a.PeerPublicKey, b.PeerPublicKey, StringComparison.Ordinal) &&
               string.Equals(a.PreSharedKey, b.PreSharedKey, StringComparison.Ordinal) &&
               AreStringSequencesEqual(a.LocalAddresses, b.LocalAddresses, StringComparer.Ordinal) &&
               AreIntSequencesEqual(a.Reserved, b.Reserved) &&
               a.Mtu == b.Mtu;
    }

    private static bool AreDictionariesEqual(Dictionary<string, string>? a, Dictionary<string, string>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;

        foreach (var kv in a!)
        {
            if (!b!.TryGetValue(kv.Key, out var bVal) || !string.Equals(kv.Value, bVal, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreStringSequencesEqual(List<string>? a, List<string>? b, StringComparer comparer)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;

        for (var i = 0; i < countA; i++)
        {
            if (!comparer.Equals(a![i], b![i])) return false;
        }
        return true;
    }

    private static bool AreIntSequencesEqual(List<int>? a, List<int>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;

        for (var i = 0; i < countA; i++)
        {
            if (a![i] != b![i]) return false;
        }
        return true;
    }

    private static bool AreExtraFieldsEqual(Dictionary<string, JsonElement>? a, Dictionary<string, JsonElement>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;

        foreach (var kv in a!)
        {
            if (!b!.TryGetValue(kv.Key, out var bEl)) return false;
            if (kv.Value.ValueKind == JsonValueKind.Undefined || bEl.ValueKind == JsonValueKind.Undefined)
            {
                if (kv.Value.ValueKind != bEl.ValueKind) return false;
                continue;
            }

            var nodeA = JsonNode.Parse(kv.Value.GetRawText());
            var nodeB = JsonNode.Parse(bEl.GetRawText());
            if (!JsonNode.DeepEquals(nodeA, nodeB)) return false;
        }
        return true;
    }
}

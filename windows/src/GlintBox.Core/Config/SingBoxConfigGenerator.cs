using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using GlintBox.Core.Models;

namespace GlintBox.Core.Config;

public sealed class ConfigGenerationOptions
{
    public string RuleSetsDirectory { get; set; } = string.Empty;
    public string CacheDbPath { get; set; } = "cache.db";
    public string LogLevel { get; set; } = "info";
}

public sealed class SingBoxConfigGenerator
{
    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true
    };

    private static readonly string[] GoogleProxyOverrideDomains =
    {
        "gstatic.com",
        "googleapis.com",
        "google.com",
        "googleusercontent.com",
        "ggpht.com",
        "gvt1.com",
        "gvt2.com",
        "recaptcha.net",
        "ampproject.org"
    };

    public string Generate(AppState state, ConfigGenerationOptions options)
    {
        if (state.ProfileMode == ConfigProfileMode.RawJson &&
            !string.IsNullOrWhiteSpace(state.ActiveRawProfileId))
        {
            var raw = state.RawProfiles.FirstOrDefault(r => r.Id == state.ActiveRawProfileId);
            if (raw is not null)
            {
                return GenerateRawOverlay(state, raw, options);
            }
        }

        return GenerateManaged(state, options);
    }

    public string GenerateManaged(AppState state, ConfigGenerationOptions options)
    {
        var root = new JsonObject
        {
            ["log"] = new JsonObject
            {
                ["level"] = options.LogLevel,
                ["timestamp"] = true
            },
            ["experimental"] = BuildExperimental(state, options),
            ["dns"] = BuildDns(state, options),
            ["inbounds"] = BuildInbounds(state)
        };

        var (outbounds, endpoints, activeProxyTags) = BuildOutboundsAndEndpoints(state);
        if (endpoints.Count > 0)
        {
            root["endpoints"] = endpoints;
        }
        root["outbounds"] = outbounds;
        root["route"] = BuildRoute(state, options, activeProxyTags);

        return root.ToJsonString(PrettyOptions);
    }

    public string GenerateSingleNodeTestConfig(NodeProfile node, int mixedPort, string? logLevel = "warn")
    {
        var tempState = new AppState
        {
            ActiveNodeId = node.Id,
            EnableSystemProxy = false,
            EnableTun = false,
            MixedPort = mixedPort,
            ClashApiPort = 0,
            RoutingMode = RoutingMode.Global,
            Nodes = new List<NodeProfile> { node },
            ClaudePreset = new ClaudePresetConfig { Enabled = false },
            DnsOverride = new DnsOverrideConfig { Enabled = true, EnableFakeIpInTun = false, EnableSniff = true }
        };

        var root = new JsonObject
        {
            ["log"] = new JsonObject
            {
                ["level"] = logLevel ?? "warn",
                ["timestamp"] = false
            },
            ["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    BuildTypedDnsServer("dns-cn", tempState.DnsOverride.DomesticDns, tempState.DnsOverride.DomesticDnsType, detour: null),
                    BuildTypedDnsServer("dns-remote", tempState.DnsOverride.RemoteDns, "https", detour: "proxy", domainResolver: "dns-cn")
                },
                ["final"] = "dns-remote",
                ["strategy"] = "prefer_ipv4"
            },
            ["inbounds"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "mixed",
                    ["tag"] = "mixed-in",
                    ["listen"] = "127.0.0.1",
                    ["listen_port"] = mixedPort
                }
            }
        };

        var (outbounds, endpoints, _) = BuildOutboundsAndEndpoints(tempState);
        if (endpoints.Count > 0)
        {
            root["endpoints"] = endpoints;
        }
        root["outbounds"] = outbounds;
        root["route"] = new JsonObject
        {
            ["default_domain_resolver"] = "dns-cn",
            ["rules"] = new JsonArray
            {
                new JsonObject { ["action"] = "sniff" },
                new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" }
            },
            ["final"] = "proxy"
        };

        return root.ToJsonString(PrettyOptions);
    }

    private string GenerateRawOverlay(AppState state, RawProfileConfig raw, ConfigGenerationOptions options)
    {
        var node = JsonNode.Parse(raw.RawJson, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        }) as JsonObject ?? throw new InvalidOperationException("原始配置 JSON 根节点不是对象");

        if (raw.InjectClashApi)
        {
            var exp = node["experimental"] as JsonObject ?? new JsonObject();
            exp["clash_api"] = new JsonObject
            {
                ["external_controller"] = $"127.0.0.1:{state.ClashApiPort}",
                ["secret"] = state.ClashApiSecret,
                ["default_mode"] = ToClashMode(state.RoutingMode)
            };
            node["experimental"] = exp;
        }

        var existingOutbounds = node["outbounds"] as JsonArray ?? new JsonArray();
        var firstOutboundTag = existingOutbounds
            .Select(o => o?["tag"]?.GetValue<string>())
            .FirstOrDefault(t => !string.IsNullOrEmpty(t) && t is not "direct" and not "block" and not "dns");

        if (raw.OverlayInbounds)
        {
            node["inbounds"] = BuildInbounds(state);
        }

        if (raw.OverlayDns)
        {
            node["dns"] = BuildDns(state, options, overrideRemoteDetour: firstOutboundTag, overrideClaudeDetour: firstOutboundTag);

            var route = node["route"] as JsonObject ?? new JsonObject();
            route["default_domain_resolver"] ??= "dns-bootstrap";

            var rsArr = route["rule_set"] as JsonArray ?? new JsonArray();
            void AddLocalRuleSetIfMissing(string tag, string file)
            {
                if (!FileExistsIn(options.RuleSetsDirectory, file)) return;
                if (rsArr.Any(x => x?["tag"]?.GetValue<string>() == tag)) return;
                rsArr.Add(new JsonObject
                {
                    ["type"] = "local",
                    ["tag"] = tag,
                    ["format"] = "binary",
                    ["path"] = Path.Combine(options.RuleSetsDirectory, file)
                });
            }

            AddLocalRuleSetIfMissing("geosite-private", "geosite-private.srs");
            AddLocalRuleSetIfMissing("geosite-cn", "geosite-cn.srs");
            if (rsArr.Count > 0) route["rule_set"] = rsArr;

            var rules = route["rules"] as JsonArray ?? new JsonArray();
            var hasHijackDns = rules.Any(r => r?["action"]?.GetValue<string>() == "hijack-dns");
            if (!hasHijackDns)
            {
                var insertIdx = rules.Count > 0 && rules[0]?["action"]?.GetValue<string>() == "sniff" ? 1 : 0;
                rules.Insert(insertIdx, new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" });
                route["rules"] = rules;
            }

            node["route"] = route;
        }

        if (raw.OverlayClaudePreset && state.ClaudePreset.Enabled)
        {
            var route = node["route"] as JsonObject ?? new JsonObject();
            var rules = route["rules"] as JsonArray ?? new JsonArray();
            var targetTag = firstOutboundTag ?? "proxy";
            var claudeRules = BuildClaudeRouteRules(state, targetTag, hasAntropicRuleSet: FileExistsIn(options.RuleSetsDirectory, "geosite-anthropic.srs"));
            // Insert Claude rules right after sniff/hijack-dns
            var insertIdx = 0;
            for (var i = 0; i < rules.Count; i++)
            {
                var action = rules[i]?["action"]?.GetValue<string>();
                if (action is "sniff" or "hijack-dns")
                {
                    insertIdx = i + 1;
                }
            }
            foreach (var cr in claudeRules.AsEnumerable().Reverse())
            {
                rules.Insert(insertIdx, cr);
            }
            route["rules"] = rules;

            if (FileExistsIn(options.RuleSetsDirectory, "geosite-anthropic.srs"))
            {
                var rsArr = route["rule_set"] as JsonArray ?? new JsonArray();
                if (!rsArr.Any(x => x?["tag"]?.GetValue<string>() == "geosite-anthropic"))
                {
                    rsArr.Add(new JsonObject
                    {
                        ["type"] = "local",
                        ["tag"] = "geosite-anthropic",
                        ["format"] = "binary",
                        ["path"] = Path.Combine(options.RuleSetsDirectory, "geosite-anthropic.srs")
                    });
                }
                route["rule_set"] = rsArr;
            }
            node["route"] = route;
        }

        if (existingOutbounds.Any(o => string.Equals(o?["tag"]?.GetValue<string>(), "direct", StringComparison.Ordinal)))
        {
            var route = node["route"] as JsonObject ?? new JsonObject();
            var rules = route["rules"] as JsonArray ?? new JsonArray();
            var hasRemoteHostDirect = rules.Any(r =>
                r?["process_name"] is JsonArray arr &&
                arr.Any(x => string.Equals(x?.GetValue<string>(), "GlintBox.RemoteHost.exe", StringComparison.OrdinalIgnoreCase)));
            if (!hasRemoteHostDirect)
            {
                var insertIdx = 0;
                for (var i = 0; i < rules.Count; i++)
                {
                    var action = rules[i]?["action"]?.GetValue<string>();
                    if (action is "sniff" or "hijack-dns" || rules[i]?["ip_is_private"]?.GetValue<bool>() == true)
                    {
                        insertIdx = i + 1;
                    }
                }
                rules.Insert(insertIdx, new JsonObject
                {
                    ["process_name"] = new JsonArray("GlintBox.RemoteHost.exe"),
                    ["outbound"] = "direct"
                });
                route["rules"] = rules;
                node["route"] = route;
            }
        }

        return node.ToJsonString(PrettyOptions);
    }

    private static JsonObject BuildExperimental(AppState state, ConfigGenerationOptions options)
    {
        var cacheFile = new JsonObject
        {
            ["enabled"] = true,
            ["path"] = options.CacheDbPath,
            ["store_dns"] = true
        };

        if (state.EnableTun && state.DnsOverride.Enabled && state.DnsOverride.EnableFakeIpInTun)
        {
            cacheFile["store_fakeip"] = true;
        }

        return new JsonObject
        {
            ["cache_file"] = cacheFile,
            ["clash_api"] = new JsonObject
            {
                ["external_controller"] = $"127.0.0.1:{state.ClashApiPort}",
                ["secret"] = state.ClashApiSecret,
                ["default_mode"] = ToClashMode(state.RoutingMode)
            }
        };
    }

    private static JsonObject BuildDns(
        AppState state,
        ConfigGenerationOptions options,
        string? overrideRemoteDetour = null,
        string? overrideClaudeDetour = null)
    {
        var dnsCfg = state.DnsOverride;
        var servers = new JsonArray();
        var rules = new JsonArray();
        var remoteDetour = overrideRemoteDetour ?? (state.Nodes.Count > 0 ? "proxy" : null);
        var claudeDetour = overrideClaudeDetour ?? (state.Nodes.Count > 0 ? "claude" : null);
        var proxyAvailable = !string.IsNullOrEmpty(remoteDetour);

        // 1. Pure-IP or pure-IP DoH/DoT bootstrap DNS (never resolves via hostname to avoid circular lookup) + Domestic DNS
        const string bootstrapTag = "dns-bootstrap";
        var normalizedBootstrap = NormalizeBootstrapDns(dnsCfg.BootstrapDns);
        if (normalizedBootstrap.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            normalizedBootstrap.StartsWith("tls://", StringComparison.OrdinalIgnoreCase))
        {
            servers.Add(BuildTypedDnsServer(
                bootstrapTag,
                normalizedBootstrap,
                InferDnsType(normalizedBootstrap),
                detour: null,
                domainResolver: null));
        }
        else
        {
            servers.Add(new JsonObject
            {
                ["tag"] = bootstrapTag,
                ["type"] = "udp",
                ["server"] = normalizedBootstrap,
                ["server_port"] = 53
            });
        }

        if (!state.EnableTun)
        {
            servers.Add(new JsonObject
            {
                ["type"] = "local",
                ["tag"] = "dns-local"
            });
        }

        var domesticTag = "dns-cn";
        servers.Add(BuildTypedDnsServer(domesticTag, dnsCfg.DomesticDns, dnsCfg.DomesticDnsType, detour: null, domainResolver: bootstrapTag));

        // 2. Remote DNS (routed via proxy when available)
        var remoteTag = "dns-remote";
        if (dnsCfg.Enabled)
        {
            servers.Add(BuildTypedDnsServer(
                remoteTag,
                dnsCfg.RemoteDns,
                InferDnsType(dnsCfg.RemoteDns),
                detour: remoteDetour,
                domainResolver: bootstrapTag));
        }
        else
        {
            remoteTag = domesticTag;
        }

        // 3. Dedicated Claude DNS (uses Claude outbound so DNS exits from Claude node)
        var claudeDnsTag = remoteTag;
        if (state.ClaudePreset.Enabled && state.ClaudePreset.ForceRemoteDns && dnsCfg.Enabled && !string.IsNullOrEmpty(claudeDetour))
        {
            claudeDnsTag = "dns-claude";
            servers.Add(BuildTypedDnsServer(
                claudeDnsTag,
                dnsCfg.RemoteDns,
                InferDnsType(dnsCfg.RemoteDns),
                detour: claudeDetour,
                domainResolver: bootstrapTag));
        }

        // 4. Static Hosts
        if (dnsCfg.Enabled && dnsCfg.StaticHosts.Count > 0)
        {
            var predefined = new JsonObject();
            foreach (var kv in dnsCfg.StaticHosts)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    predefined[kv.Key.Trim()] = kv.Value.Trim();
                }
            }
            if (predefined.Count > 0)
            {
                servers.Add(new JsonObject
                {
                    ["type"] = "hosts",
                    ["tag"] = "dns-hosts",
                    ["predefined"] = predefined
                });
                rules.Add(new JsonObject
                {
                    ["domain"] = new JsonArray(predefined.Select(p => (JsonNode)JsonValue.Create(p.Key)!).ToArray()),
                    ["server"] = "dns-hosts"
                });
            }
        }

        // 5. FakeIP (TUN only)
        var useFakeIp = state.EnableTun && dnsCfg.Enabled && dnsCfg.EnableFakeIpInTun && state.RoutingMode != RoutingMode.Direct;
        if (useFakeIp)
        {
            servers.Add(new JsonObject
            {
                ["type"] = "fakeip",
                ["tag"] = "dns-fakeip",
                ["inet4_range"] = string.IsNullOrWhiteSpace(dnsCfg.FakeIpInet4Range) ? "198.18.0.0/15" : dnsCfg.FakeIpInet4Range.Trim(),
                ["inet6_range"] = string.IsNullOrWhiteSpace(dnsCfg.FakeIpInet6Range) ? "fc00::/18" : dnsCfg.FakeIpInet6Range.Trim()
            });
        }

        var hasPrivateRs = FileExistsIn(options.RuleSetsDirectory, "geosite-private.srs");
        var hasCnRs = FileExistsIn(options.RuleSetsDirectory, "geosite-cn.srs");
        var hasAnthropicRs = FileExistsIn(options.RuleSetsDirectory, "geosite-anthropic.srs");
        var domesticClientSubnet = string.IsNullOrWhiteSpace(dnsCfg.ClientSubnet)
            ? null
            : dnsCfg.ClientSubnet.Trim();
        var isIpv4Only = string.Equals(dnsCfg.Ipv6Strategy, "ipv4_only", StringComparison.OrdinalIgnoreCase);
        var tunHasIpv6 = dnsCfg.Ipv6Strategy is "prefer_ipv6" or "ipv6_only" or "as_is";

        // 6. DNS Rules
        if (hasPrivateRs)
        {
            rules.Add(new JsonObject
            {
                ["rule_set"] = new JsonArray("geosite-private"),
                ["server"] = state.EnableTun ? domesticTag : "dns-local"
            });
        }

        var includeClaudeDns = state.ClaudePreset.Enabled &&
                               state.ClaudePreset.ForceRemoteDns &&
                               state.RoutingMode != RoutingMode.Direct &&
                               proxyAvailable;
        var effectiveClaudeDomains = includeClaudeDns ? GetEffectiveClaudeDomains(state) : new List<string>();
        var exactClaudeDomains = includeClaudeDns ? GetExactClaudeRuleDomains(state) : new List<string>();
        var forceDomestic = dnsCfg.Enabled ? NormalizeDomainList(dnsCfg.ForceDomesticDnsDomains) : new List<string>();
        var forceRemote = dnsCfg.Enabled ? NormalizeDomainList(dnsCfg.ForceRemoteDnsDomains) : new List<string>();

        if (useFakeIp)
        {
            var suppressFakeIpIpv6 = isIpv4Only || !tunHasIpv6;
            var globalFakeIpQueryTypes = suppressFakeIpIpv6 ? new[] { "A" } : new[] { "A", "AAAA" };
            var globalSuppressTypes = suppressFakeIpIpv6 ? new[] { "AAAA", "HTTPS", "SVCB" } : new[] { "HTTPS", "SVCB" };

            // 6a. Domestic / LAN exclusions MUST precede FakeIP and Claude catch-all rules
            AppendDomesticSuffixRule(rules, forceDomestic, domesticTag, domesticClientSubnet);
            AppendDomesticSuffixRule(rules, NormalizeDomainList(dnsCfg.FakeIpExcludeDomains), domesticTag, domesticClientSubnet);

            // 6b. Claude DNS rules (suppress HTTPS/SVCB and unroutable AAAA in FakeIP, answer A via FakeIP, fallback other records to dns-claude)
            if (includeClaudeDns)
            {
                var claudeIpv4Only = state.ClaudePreset.ForceIpv4 || suppressFakeIpIpv6;
                var claudeFakeIpTypes = claudeIpv4Only ? new[] { "A" } : new[] { "A", "AAAA" };
                var claudeSuppressTypes = claudeIpv4Only ? new[] { "AAAA", "HTTPS", "SVCB" } : new[] { "HTTPS", "SVCB" };

                AppendClaudeDnsMatcherRules(rules, hasAnthropicRs, exactClaudeDomains, effectiveClaudeDomains, r =>
                {
                    r["query_type"] = ToJsonStringArray(claudeSuppressTypes);
                    r["action"] = "predefined";
                    r["rcode"] = "NOERROR";
                });

                AppendClaudeDnsMatcherRules(rules, hasAnthropicRs, exactClaudeDomains, effectiveClaudeDomains, r =>
                {
                    r["query_type"] = ToJsonStringArray(claudeFakeIpTypes);
                    r["server"] = "dns-fakeip";
                });

                AppendClaudeDnsMatcherRules(rules, hasAnthropicRs, exactClaudeDomains, effectiveClaudeDomains, r =>
                {
                    r["server"] = claudeDnsTag;
                });
            }

            // 6c. Force-remote domains also suppress HTTPS/SVCB in FakeIP and resolve via FakeIP (with non-A/AAAA fallback to remoteTag)
            if (forceRemote.Count > 0)
            {
                rules.Add(new JsonObject
                {
                    ["domain_suffix"] = ToJsonStringArray(forceRemote),
                    ["query_type"] = ToJsonStringArray(globalSuppressTypes),
                    ["action"] = "predefined",
                    ["rcode"] = "NOERROR"
                });
                rules.Add(new JsonObject
                {
                    ["domain_suffix"] = ToJsonStringArray(forceRemote),
                    ["query_type"] = ToJsonStringArray(globalFakeIpQueryTypes),
                    ["server"] = "dns-fakeip"
                });
                rules.Add(new JsonObject
                {
                    ["domain_suffix"] = ToJsonStringArray(forceRemote),
                    ["server"] = remoteTag
                });
            }

            // 6c-2. Google CDN anti-CN-hijack override MUST precede geosite-cn so gstatic/googleapis never resolve to China IPs
            if (state.RoutingMode == RoutingMode.Rule && proxyAvailable)
            {
                rules.Add(new JsonObject
                {
                    ["domain_suffix"] = ToJsonStringArray(GoogleProxyOverrideDomains),
                    ["query_type"] = ToJsonStringArray(globalSuppressTypes),
                    ["action"] = "predefined",
                    ["rcode"] = "NOERROR"
                });
                rules.Add(new JsonObject
                {
                    ["domain_suffix"] = ToJsonStringArray(GoogleProxyOverrideDomains),
                    ["query_type"] = ToJsonStringArray(globalFakeIpQueryTypes),
                    ["server"] = "dns-fakeip"
                });
                rules.Add(new JsonObject
                {
                    ["domain_suffix"] = ToJsonStringArray(GoogleProxyOverrideDomains),
                    ["server"] = remoteTag
                });
            }

            // 6d. Domestic CN rule_set resolves via domesticTag
            if (state.RoutingMode == RoutingMode.Rule && hasCnRs)
            {
                var cnRule = new JsonObject
                {
                    ["rule_set"] = new JsonArray("geosite-cn"),
                    ["server"] = domesticTag
                };
                if (!string.IsNullOrEmpty(domesticClientSubnet))
                {
                    cnRule["client_subnet"] = domesticClientSubnet;
                }
                rules.Add(cnRule);
            }

            // 6e. Catch-all FakeIP for unmatched overseas traffic (suppress HTTPS/SVCB and optionally AAAA first so browsers get ~0ms A FakeIP without 400ms+ DoH Type65 stall)
            rules.Add(new JsonObject
            {
                ["query_type"] = ToJsonStringArray(globalSuppressTypes),
                ["action"] = "predefined",
                ["rcode"] = "NOERROR"
            });
            rules.Add(new JsonObject
            {
                ["query_type"] = ToJsonStringArray(globalFakeIpQueryTypes),
                ["server"] = "dns-fakeip"
            });
        }
        else
        {
            // RealIP mode: Hosts -> Private -> Claude (dns-claude) -> ForceDomestic -> ForceRemote -> Google override -> CN -> Final
            if (includeClaudeDns)
            {
                if (state.ClaudePreset.ForceIpv4)
                {
                    AppendClaudeDnsMatcherRules(rules, hasAnthropicRs, exactClaudeDomains, effectiveClaudeDomains, r =>
                    {
                        r["query_type"] = new JsonArray("AAAA");
                        r["action"] = "predefined";
                        r["rcode"] = "NOERROR";
                    });
                }

                AppendClaudeDnsMatcherRules(rules, hasAnthropicRs, exactClaudeDomains, effectiveClaudeDomains, r =>
                {
                    r["server"] = claudeDnsTag;
                });
            }

            AppendDomesticSuffixRule(rules, forceDomestic, domesticTag, domesticClientSubnet);

            if (forceRemote.Count > 0)
            {
                rules.Add(new JsonObject
                {
                    ["domain_suffix"] = ToJsonStringArray(forceRemote),
                    ["server"] = remoteTag
                });
            }

            if (state.RoutingMode == RoutingMode.Rule && proxyAvailable)
            {
                rules.Add(new JsonObject
                {
                    ["domain_suffix"] = ToJsonStringArray(GoogleProxyOverrideDomains),
                    ["server"] = remoteTag
                });
            }

            if (state.RoutingMode == RoutingMode.Rule && hasCnRs)
            {
                var cnRule = new JsonObject
                {
                    ["rule_set"] = new JsonArray("geosite-cn"),
                    ["server"] = domesticTag
                };
                if (!string.IsNullOrEmpty(domesticClientSubnet))
                {
                    cnRule["client_subnet"] = domesticClientSubnet;
                }
                rules.Add(cnRule);
            }
        }

        var finalServer = state.RoutingMode == RoutingMode.Direct ||
                          string.Equals(dnsCfg.FinalDnsTarget, "domestic", StringComparison.OrdinalIgnoreCase)
            ? domesticTag
            : remoteTag;

        var dnsObj = new JsonObject
        {
            ["servers"] = servers,
            ["rules"] = rules,
            ["final"] = finalServer,
            ["timeout"] = $"{Math.Clamp(dnsCfg.QueryTimeoutSeconds, 2, 30)}s"
        };

        if (!string.IsNullOrWhiteSpace(dnsCfg.Ipv6Strategy) && dnsCfg.Ipv6Strategy != "as_is")
        {
            dnsObj["strategy"] = dnsCfg.Ipv6Strategy;
        }
        if (dnsCfg.ReverseMapping)
        {
            dnsObj["reverse_mapping"] = true;
        }
        if (dnsCfg.DisableCache)
        {
            dnsObj["disable_cache"] = true;
        }
        else if (dnsCfg.DisableExpire)
        {
            dnsObj["disable_expire"] = true;
        }
        else if (dnsCfg.EnableOptimisticCache)
        {
            dnsObj["optimistic"] = new JsonObject
            {
                ["enabled"] = true,
                ["timeout"] = "3d"
            };
        }

        return dnsObj;
    }

    private static JsonArray BuildInbounds(AppState state)
    {
        var arr = new JsonArray();
        var listenAddr = state.AllowLan ? "0.0.0.0" : "127.0.0.1";

        // Always keep mixed inbound so local tools, diagnostics, and subscription proxy fetches work even in pure TUN mode
        arr.Add(new JsonObject
        {
            ["type"] = "mixed",
            ["tag"] = "mixed-in",
            ["listen"] = listenAddr,
            ["listen_port"] = state.MixedPort
        });

        if (state.EnableTun)
        {
            var tunAddrs = new JsonArray("172.19.0.1/30");
            if (state.DnsOverride.Ipv6Strategy is "prefer_ipv6" or "ipv6_only" or "as_is")
            {
                tunAddrs.Add("fdfe:dcba:9876::1/126");
            }

            arr.Add(new JsonObject
            {
                ["type"] = "tun",
                ["tag"] = "tun-in",
                ["interface_name"] = "GlintBoxTun",
                ["address"] = tunAddrs,
                ["mtu"] = 1500,
                ["auto_route"] = true,
                ["strict_route"] = state.DnsOverride.TunStrictRoute,
                ["stack"] = "mixed"
            });
        }

        return arr;
    }

    private static (JsonArray Outbounds, JsonArray Endpoints, List<string> ActiveProxyTags) BuildOutboundsAndEndpoints(AppState state)
    {
        var outbounds = new JsonArray();
        var endpoints = new JsonArray();
        var proxyTags = new List<string>();
        var tagToNode = new Dictionary<string, NodeProfile>();

        foreach (var node in state.Nodes)
        {
            if (node.Protocol == NodeProtocol.WireGuard)
            {
                endpoints.Add(BuildWireGuardEndpoint(node, node.Tag));
                proxyTags.Add(node.Tag);
                tagToNode[node.Tag] = node;
            }
            else
            {
                var ob = BuildProxyOutbound(node, node.Tag, detourTag: null);
                outbounds.Add(ob);
                proxyTags.Add(node.Tag);
                tagToNode[node.Tag] = node;
            }
        }

        var directOutbound = new JsonObject
        {
            ["type"] = "direct",
            ["tag"] = "direct"
        };

        // Main selector ("proxy")
        var selectorMembers = new JsonArray();
        foreach (var t in proxyTags)
        {
            selectorMembers.Add(t);
        }
        if (selectorMembers.Count == 0)
        {
            selectorMembers.Add("direct");
        }

        var activeNode = state.Nodes.FirstOrDefault(n => n.Id == state.ActiveNodeId) ?? state.Nodes.FirstOrDefault();
        var defaultProxyTag = activeNode?.Tag ?? "direct";

        outbounds.Insert(0, new JsonObject
        {
            ["type"] = "selector",
            ["tag"] = "proxy",
            ["outbounds"] = selectorMembers,
            ["default"] = defaultProxyTag,
            ["interrupt_exist_connections"] = true
        });

        // Dedicated Claude selector ("claude") when ClaudePreset is enabled
        if (state.ClaudePreset.Enabled)
        {
            var claudeLanding = state.Nodes.FirstOrDefault(n => n.Id == state.ClaudePreset.DedicatedNodeId);
            var claudeTransit = state.Nodes.FirstOrDefault(n => n.Id == state.ClaudePreset.ChainTransitNodeId);

            var claudeMembers = new JsonArray();
            string claudeDefault;

            if (claudeLanding is not null && claudeTransit is not null && claudeLanding.Id != claudeTransit.Id)
            {
                const string chainTag = "claude-chain";
                if (claudeLanding.Protocol == NodeProtocol.WireGuard)
                {
                    endpoints.Add(BuildWireGuardEndpoint(claudeLanding, chainTag, detourTag: claudeTransit.Tag));
                }
                else
                {
                    outbounds.Add(BuildProxyOutbound(claudeLanding, chainTag, detourTag: claudeTransit.Tag));
                }
                // Lock selector strictly to dedicated chain outbound so Claude traffic cannot drift
                claudeMembers.Add(chainTag);
                claudeDefault = chainTag;
            }
            else if (claudeLanding is not null)
            {
                // Lock selector strictly to dedicated landing node
                claudeMembers.Add(claudeLanding.Tag);
                claudeDefault = claudeLanding.Tag;
            }
            else
            {
                foreach (var t in proxyTags) claudeMembers.Add(t);
                if (claudeMembers.Count == 0) claudeMembers.Add("direct");
                claudeDefault = defaultProxyTag;
            }

            outbounds.Insert(1, new JsonObject
            {
                ["type"] = "selector",
                ["tag"] = "claude",
                ["outbounds"] = claudeMembers,
                ["default"] = claudeDefault,
                ["interrupt_exist_connections"] = true
            });
        }

        outbounds.Add(directOutbound);
        return (outbounds, endpoints, proxyTags);
    }

    private static JsonObject BuildRoute(AppState state, ConfigGenerationOptions options, List<string> activeProxyTags)
    {
        var rules = new JsonArray();
        var ruleSets = new JsonArray();
        var rsDir = options.RuleSetsDirectory;

        var usedRuleSets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void EnsureRuleSet(string tag, string fileName)
        {
            if (usedRuleSets.Contains(tag)) return;
            if (!FileExistsIn(rsDir, fileName)) return;
            usedRuleSets.Add(tag);
            ruleSets.Add(new JsonObject
            {
                ["type"] = "local",
                ["tag"] = tag,
                ["format"] = "binary",
                ["path"] = Path.Combine(rsDir, fileName)
            });
        }

        if (state.DnsOverride.EnableSniff)
        {
            rules.Add(new JsonObject
            {
                ["action"] = "sniff",
                ["timeout"] = $"{Math.Clamp(state.DnsOverride.SniffTimeoutMs, 100, 3000)}ms"
            });
        }

        // Ensure rule_sets referenced by DNS rules are always declared in route.rule_set
        if (FileExistsIn(rsDir, "geosite-private.srs"))
        {
            EnsureRuleSet("geosite-private", "geosite-private.srs");
        }
        if (state.ClaudePreset.Enabled && state.RoutingMode != RoutingMode.Direct && FileExistsIn(rsDir, "geosite-anthropic.srs"))
        {
            EnsureRuleSet("geosite-anthropic", "geosite-anthropic.srs");
        }
        if (state.RoutingMode == RoutingMode.Rule && FileExistsIn(rsDir, "geosite-cn.srs"))
        {
            EnsureRuleSet("geosite-cn", "geosite-cn.srs");
        }

        rules.Add(new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" });
        // Catch port 53 traffic to private ISP/router IPs before ip_is_private -> direct
        rules.Add(new JsonObject { ["port"] = 53, ["action"] = "hijack-dns" });
        rules.Add(new JsonObject { ["ip_is_private"] = true, ["outbound"] = "direct" });
        // Always bypass VPN proxy for GlintBox.RemoteHost.exe so LAN / IPv6 / HK GCP relay stay direct without double-hop latency
        rules.Add(new JsonObject
        {
            ["process_name"] = new JsonArray("GlintBox.RemoteHost.exe"),
            ["outbound"] = "direct"
        });
        rules.Add(new JsonObject { ["clash_mode"] = "direct", ["outbound"] = "direct" });

        var hasAnthropic = state.ClaudePreset.Enabled &&
                           state.RoutingMode != RoutingMode.Direct &&
                           FileExistsIn(rsDir, "geosite-anthropic.srs");
        if (hasAnthropic)
        {
            EnsureRuleSet("geosite-anthropic", "geosite-anthropic.srs");
        }

        // Fast ICMP QUIC/STUN reject rules MUST precede CustomRules so Claude preset domain/IP rules cannot shadow them
        if (state.ClaudePreset.Enabled && state.RoutingMode != RoutingMode.Direct)
        {
            foreach (var cr in BuildClaudeRejectRules(state, hasAnthropic))
            {
                rules.Add(cr);
            }
        }

        if (state.DnsOverride.BlockProxyQuic && state.RoutingMode != RoutingMode.Direct && activeProxyTags.Count > 0)
        {
            rules.Add(new JsonObject
            {
                ["protocol"] = "quic",
                ["action"] = "reject",
                ["method"] = "default"
            });
        }

        // Custom user rules (highest priority after fast sniffed QUIC & Claude STUN/QUIC reject)
        foreach (var cr in state.CustomRules.Where(r => r.Enabled).OrderBy(r => r.Order))
        {
            var rObj = BuildCustomRuleObject(cr, state, rsDir, EnsureRuleSet);
            if (rObj is not null)
            {
                rules.Add(rObj);
            }
        }

        // Claude Preset outbound rules (never fallback to direct)
        if (state.ClaudePreset.Enabled && state.RoutingMode != RoutingMode.Direct)
        {
            var claudeTarget = activeProxyTags.Count > 0
                ? "claude"
                : (state.ClaudePreset.LinkKillSwitch ? "__reject__" : "direct");

            foreach (var cr in BuildClaudeOutboundRules(state, claudeTarget, hasAnthropic))
            {
                rules.Add(cr);
            }
        }

        if (state.DnsOverride.BlockProxyQuic && state.RoutingMode != RoutingMode.Direct && activeProxyTags.Count > 0)
        {
            rules.Add(new JsonObject
            {
                ["clash_mode"] = "global",
                ["network"] = "udp",
                ["port"] = 443,
                ["action"] = "reject",
                ["method"] = "default"
            });
        }

        rules.Add(new JsonObject { ["clash_mode"] = "global", ["outbound"] = "proxy" });

        // Built-in Rule Mode routing
        if (state.RoutingMode == RoutingMode.Rule)
        {
            if (FileExistsIn(rsDir, "geosite-private.srs"))
            {
                EnsureRuleSet("geosite-private", "geosite-private.srs");
                rules.Add(new JsonObject
                {
                    ["rule_set"] = new JsonArray("geosite-private"),
                    ["outbound"] = "direct"
                });
            }

            // Override geosite-cn for Google static asset CDNs so gstatic/googleapis/recaptcha never get hijacked to slow mainland IPs
            if (activeProxyTags.Count > 0)
            {
                if (state.DnsOverride.BlockProxyQuic)
                {
                    rules.Add(new JsonObject
                    {
                        ["domain_suffix"] = ToJsonStringArray(GoogleProxyOverrideDomains),
                        ["network"] = "udp",
                        ["port"] = 443,
                        ["action"] = "reject",
                        ["method"] = "default"
                    });
                }

                rules.Add(new JsonObject
                {
                    ["domain_suffix"] = ToJsonStringArray(GoogleProxyOverrideDomains),
                    ["outbound"] = "proxy"
                });
            }

            if (FileExistsIn(rsDir, "geosite-cn.srs"))
            {
                EnsureRuleSet("geosite-cn", "geosite-cn.srs");
                rules.Add(new JsonObject
                {
                    ["rule_set"] = new JsonArray("geosite-cn"),
                    ["outbound"] = "direct"
                });
            }

            if (FileExistsIn(rsDir, "geoip-cn.srs"))
            {
                EnsureRuleSet("geoip-cn", "geoip-cn.srs");
                rules.Add(new JsonObject
                {
                    ["rule_set"] = new JsonArray("geoip-cn"),
                    ["outbound"] = "direct"
                });
            }

            if (state.DnsOverride.BlockProxyQuic && activeProxyTags.Count > 0)
            {
                rules.Add(new JsonObject
                {
                    ["network"] = "udp",
                    ["port"] = 443,
                    ["action"] = "reject",
                    ["method"] = "default"
                });
            }

            if (FileExistsIn(rsDir, "geosite-geolocation-!cn.srs"))
            {
                EnsureRuleSet("geosite-geolocation-!cn", "geosite-geolocation-!cn.srs");
                rules.Add(new JsonObject
                {
                    ["rule_set"] = new JsonArray("geosite-geolocation-!cn"),
                    ["outbound"] = "proxy"
                });
            }
        }

        var routeObj = new JsonObject
        {
            ["default_domain_resolver"] = "dns-bootstrap",
            ["auto_detect_interface"] = true,
            ["rules"] = rules,
            ["final"] = state.RoutingMode == RoutingMode.Direct ? "direct" : "proxy"
        };

        if (ruleSets.Count > 0)
        {
            routeObj["rule_set"] = ruleSets;
        }

        return routeObj;
    }

    private static JsonArray ToJsonStringArray(IEnumerable<string> values) =>
        new(values.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());

    private static void AppendDomesticSuffixRule(JsonArray rules, List<string> domains, string domesticTag, string? domesticClientSubnet)
    {
        if (domains.Count == 0) return;
        var rule = new JsonObject
        {
            ["domain_suffix"] = ToJsonStringArray(domains),
            ["server"] = domesticTag
        };
        if (!string.IsNullOrEmpty(domesticClientSubnet))
        {
            rule["client_subnet"] = domesticClientSubnet;
        }
        rules.Add(rule);
    }

    private static void AppendClaudeDnsMatcherRules(
        JsonArray rules,
        bool hasAnthropicRs,
        List<string> exactClaudeDomains,
        List<string> effectiveClaudeDomains,
        Action<JsonObject> configureRule)
    {
        if (hasAnthropicRs)
        {
            var rsRule = new JsonObject { ["rule_set"] = new JsonArray("geosite-anthropic") };
            configureRule(rsRule);
            rules.Add(rsRule);
        }
        if (exactClaudeDomains.Count > 0)
        {
            var exactRule = new JsonObject { ["domain"] = ToJsonStringArray(exactClaudeDomains) };
            configureRule(exactRule);
            rules.Add(exactRule);
        }
        if (effectiveClaudeDomains.Count > 0)
        {
            var suffixRule = new JsonObject { ["domain_suffix"] = ToJsonStringArray(effectiveClaudeDomains) };
            configureRule(suffixRule);
            rules.Add(suffixRule);
        }
    }

    private static List<string> NormalizeDomainList(IEnumerable<string>? domains)
    {
        if (domains is null) return new List<string>();
        return domains
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> GetEffectiveClaudeDomains(AppState state)
    {
        var cfg = state.ClaudePreset;
        IEnumerable<string> raw = cfg.IncludeAuxiliaryDomains
            ? cfg.CustomDomains.Concat(ClaudePresetConfig.AuxiliaryAntiLeakDomains)
            : cfg.CustomDomains;

        var ruleSuffixes = state.CustomRules
            .Where(r => r.Enabled && r.Action == RuleActionType.Claude && r.MatchType == RuleMatchType.DomainSuffix)
            .SelectMany(r => r.Pattern.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        return raw
            .Concat(ruleSuffixes)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim().TrimStart('.'))
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> GetExactClaudeRuleDomains(AppState state)
    {
        return state.CustomRules
            .Where(r => r.Enabled && r.Action == RuleActionType.Claude && r.MatchType == RuleMatchType.Domain)
            .SelectMany(r => r.Pattern.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<JsonObject> BuildClaudeRouteRules(AppState state, string targetOutbound, bool hasAntropicRuleSet)
    {
        var list = BuildClaudeRejectRules(state, hasAntropicRuleSet);
        list.AddRange(BuildClaudeOutboundRules(state, targetOutbound, hasAntropicRuleSet));
        return list;
    }

    private static List<JsonObject> BuildClaudeRejectRules(AppState state, bool hasAntropicRuleSet)
    {
        var list = new List<JsonObject>();
        var domains = GetEffectiveClaudeDomains(state);
        var officialCidrs = ClaudePresetConfig.OfficialAnthropicIpCidrs;

        // Immediately reject QUIC (UDP 443) for Claude domains & official Anthropic AS399358 CIDRs (method=default sends instant ICMP unreachable)
        if (state.ClaudePreset.BlockQuic)
        {
            if (hasAntropicRuleSet)
            {
                list.Add(new JsonObject
                {
                    ["rule_set"] = new JsonArray("geosite-anthropic"),
                    ["protocol"] = "quic",
                    ["action"] = "reject",
                    ["method"] = "default"
                });
            }

            if (domains.Count > 0)
            {
                list.Add(new JsonObject
                {
                    ["domain_suffix"] = new JsonArray(domains.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()),
                    ["network"] = "udp",
                    ["port"] = 443,
                    ["action"] = "reject",
                    ["method"] = "default"
                });
            }

            if (officialCidrs.Length > 0)
            {
                list.Add(new JsonObject
                {
                    ["ip_cidr"] = new JsonArray(officialCidrs.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
                    ["network"] = "udp",
                    ["port"] = 443,
                    ["action"] = "reject",
                    ["method"] = "default"
                });
            }
        }

        if (state.ClaudePreset.BlockWebRtcStun)
        {
            var procs = state.ClaudePreset.CustomProcessNames
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (procs.Count > 0)
            {
                list.Add(new JsonObject
                {
                    ["process_name"] = new JsonArray(procs.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
                    ["network"] = "udp",
                    ["port"] = new JsonArray(3478, 19302),
                    ["action"] = "reject",
                    ["method"] = "default"
                });
            }
        }

        return list;
    }

    private static List<JsonObject> BuildClaudeOutboundRules(AppState state, string targetOutbound, bool hasAntropicRuleSet)
    {
        var list = new List<JsonObject>();
        var domains = GetEffectiveClaudeDomains(state);
        var officialCidrs = ClaudePresetConfig.OfficialAnthropicIpCidrs;

        // Route Anthropic ruleset
        if (hasAntropicRuleSet)
        {
            var r = new JsonObject { ["rule_set"] = new JsonArray("geosite-anthropic") };
            ApplyRouteAction(r, targetOutbound);
            list.Add(r);
        }

        // Route explicit Claude domains
        if (domains.Count > 0)
        {
            var r = new JsonObject
            {
                ["domain_suffix"] = new JsonArray(domains.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray())
            };
            ApplyRouteAction(r, targetOutbound);
            list.Add(r);
        }

        // Route official Anthropic ARIN AS399358 IP CIDRs (catches hardcoded IPs / DoH bypass)
        if (officialCidrs.Length > 0)
        {
            var r = new JsonObject
            {
                ["ip_cidr"] = new JsonArray(officialCidrs.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray())
            };
            ApplyRouteAction(r, targetOutbound);
            list.Add(r);
        }

        // Route Claude Desktop / CLI processes
        var procs = state.ClaudePreset.CustomProcessNames
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (procs.Count > 0)
        {
            var r = new JsonObject
            {
                ["process_name"] = new JsonArray(procs.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray())
            };
            ApplyRouteAction(r, targetOutbound);
            list.Add(r);
        }

        return list;
    }

    private static void ApplyRouteAction(JsonObject rule, string targetOutbound)
    {
        if (targetOutbound == "__reject__")
        {
            rule["action"] = "reject";
        }
        else
        {
            rule["outbound"] = targetOutbound;
        }
    }

    private static JsonObject? BuildCustomRuleObject(
        CustomRule cr,
        AppState state,
        string rsDir,
        Action<string, string> ensureRuleSet)
    {
        var pattern = cr.Pattern?.Trim();
        if (string.IsNullOrWhiteSpace(pattern)) return null;

        var items = pattern.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length == 0) return null;

        var obj = new JsonObject();
        switch (cr.MatchType)
        {
            case RuleMatchType.Domain:
                obj["domain"] = new JsonArray(items.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                break;
            case RuleMatchType.DomainSuffix:
                obj["domain_suffix"] = new JsonArray(items.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                break;
            case RuleMatchType.DomainKeyword:
                obj["domain_keyword"] = new JsonArray(items.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                break;
            case RuleMatchType.DomainRegex:
                obj["domain_regex"] = new JsonArray(items.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                break;
            case RuleMatchType.IpCidr:
                obj["ip_cidr"] = new JsonArray(items.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                break;
            case RuleMatchType.ProcessName:
                obj["process_name"] = new JsonArray(items.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                break;
            case RuleMatchType.ProcessPath:
                obj["process_path"] = new JsonArray(items.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                break;
            case RuleMatchType.GeoIp:
            {
                var rsTags = new JsonArray();
                foreach (var code in items)
                {
                    var norm = code.ToLowerInvariant();
                    var tag = $"geoip-{norm}";
                    var file = $"{tag}.srs";
                    if (FileExistsIn(rsDir, file))
                    {
                        ensureRuleSet(tag, file);
                        rsTags.Add(tag);
                    }
                }
                if (rsTags.Count == 0) return null;
                obj["rule_set"] = rsTags;
                break;
            }
            case RuleMatchType.RuleSet:
            {
                var rsTags = new JsonArray();
                foreach (var tag in items)
                {
                    var def = state.RuleSets.FirstOrDefault(r => r.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase));
                    var file = def?.LocalFileName ?? $"{tag}.srs";
                    if (FileExistsIn(rsDir, file))
                    {
                        ensureRuleSet(tag, file);
                        rsTags.Add(tag);
                    }
                }
                if (rsTags.Count == 0) return null;
                obj["rule_set"] = rsTags;
                break;
            }
            default:
                return null;
        }

        switch (cr.Action)
        {
            case RuleActionType.Reject:
                obj["action"] = "reject";
                break;
            case RuleActionType.Direct:
                obj["outbound"] = "direct";
                break;
            case RuleActionType.Claude:
                obj["outbound"] = state.ClaudePreset.Enabled ? "claude" : "proxy";
                break;
            case RuleActionType.SpecificNode:
                var target = state.Nodes.FirstOrDefault(n => n.Id == cr.TargetNodeId);
                obj["outbound"] = target?.Tag ?? "proxy";
                break;
            default:
                obj["outbound"] = "proxy";
                break;
        }

        return obj;
    }

    public static string NormalizeBootstrapDns(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return "223.5.5.5";

        if (IPAddress.TryParse(trimmed.Trim('[', ']'), out var parsedIp))
        {
            return parsedIp.ToString();
        }

        if ((trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("tls://", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            IPAddress.TryParse(uri.Host.Trim('[', ']'), out _))
        {
            return trimmed;
        }

        return "223.5.5.5";
    }

    private static JsonObject BuildTypedDnsServer(string tag, string rawAddr, string preferredType, string? detour, string? domainResolver = null)
    {
        var server = new JsonObject
        {
            ["tag"] = tag
        };

        if (rawAddr.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            (preferredType == "https" && !rawAddr.Contains("://", StringComparison.Ordinal)))
        {
            var normalizedUrl = rawAddr.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? rawAddr
                : $"https://{rawAddr.TrimEnd('/')}/dns-query";
            var uri = new Uri(normalizedUrl);
            server["type"] = "https";
            server["server"] = uri.Host;
            server["server_port"] = uri.IsDefaultPort ? 443 : uri.Port;
            if (!string.IsNullOrEmpty(uri.AbsolutePath) && uri.AbsolutePath != "/")
            {
                server["path"] = uri.AbsolutePath;
            }
            if (!IPAddress.TryParse(uri.Host, out _) && !string.IsNullOrEmpty(domainResolver))
            {
                server["domain_resolver"] = domainResolver;
            }
        }
        else if (rawAddr.StartsWith("tls://", StringComparison.OrdinalIgnoreCase) ||
                 (preferredType == "tls" && !rawAddr.Contains("://", StringComparison.Ordinal)))
        {
            var rawBody = rawAddr.StartsWith("tls://", StringComparison.OrdinalIgnoreCase)
                ? rawAddr["tls://".Length..]
                : rawAddr;
            var hostPort = rawBody.TrimEnd('/');
            var parts = hostPort.Split(':');
            server["type"] = "tls";
            server["server"] = parts[0];
            server["server_port"] = parts.Length > 1 && int.TryParse(parts[1], out var p) ? p : 853;
            if (!IPAddress.TryParse(parts[0], out _) && !string.IsNullOrEmpty(domainResolver))
            {
                server["domain_resolver"] = domainResolver;
            }
        }
        else if (rawAddr.Equals("local", StringComparison.OrdinalIgnoreCase))
        {
            server["type"] = "local";
        }
        else
        {
            var clean = rawAddr.Replace("udp://", "", StringComparison.OrdinalIgnoreCase).Trim();
            var host = clean;
            var port = 53;
            var colon = clean.LastIndexOf(':');
            if (colon > 0 && !clean.Contains(']') && int.TryParse(clean[(colon + 1)..], out var parsedPort))
            {
                host = clean[..colon];
                port = parsedPort;
            }

            server["type"] = preferredType is "tcp" ? "tcp" : "udp";
            server["server"] = host;
            server["server_port"] = port;
        }

        if (!string.IsNullOrEmpty(detour))
        {
            server["detour"] = detour;
        }

        return server;
    }

    private static string InferDnsType(string raw)
    {
        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "https";
        if (raw.StartsWith("tls://", StringComparison.OrdinalIgnoreCase)) return "tls";
        if (raw.Equals("local", StringComparison.OrdinalIgnoreCase)) return "local";
        return "udp";
    }

    private static JsonObject BuildWireGuardEndpoint(NodeProfile node, string tag, string? detourTag = null)
    {
        var wg = node.WireGuard ?? new WireGuardOptions();
        var peer = new JsonObject
        {
            ["address"] = node.Server,
            ["port"] = node.Port,
            ["public_key"] = wg.PeerPublicKey ?? string.Empty,
            ["allowed_ips"] = new JsonArray("0.0.0.0/0", "::/0")
        };

        if (!string.IsNullOrWhiteSpace(wg.PreSharedKey))
        {
            peer["pre_shared_key"] = wg.PreSharedKey;
        }

        if (wg.Reserved is { Count: > 0 })
        {
            peer["reserved"] = new JsonArray(wg.Reserved.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        }

        var ep = new JsonObject
        {
            ["type"] = "wireguard",
            ["tag"] = tag,
            ["system"] = false,
            ["mtu"] = wg.Mtu > 0 ? wg.Mtu : 1408,
            ["address"] = new JsonArray(wg.LocalAddresses.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
            ["private_key"] = wg.PrivateKey ?? string.Empty,
            ["peers"] = new JsonArray(peer)
        };

        if (!string.IsNullOrEmpty(detourTag))
        {
            ep["detour"] = detourTag;
        }

        return ep;
    }

    private static JsonObject BuildProxyOutbound(NodeProfile node, string tag, string? detourTag)
    {
        var ob = new JsonObject
        {
            ["tag"] = tag
        };

        switch (node.Protocol)
        {
            case NodeProtocol.Vless:
                ob["type"] = "vless";
                ob["server"] = node.Server;
                ob["server_port"] = node.Port;
                ob["uuid"] = node.Uuid ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(node.Flow)) ob["flow"] = node.Flow;
                if (!string.IsNullOrWhiteSpace(node.PacketEncoding)) ob["packet_encoding"] = node.PacketEncoding;
                AttachTls(ob, node);
                AttachTransport(ob, node);
                break;

            case NodeProtocol.Vmess:
                ob["type"] = "vmess";
                ob["server"] = node.Server;
                ob["server_port"] = node.Port;
                ob["uuid"] = node.Uuid ?? string.Empty;
                ob["security"] = node.Method ?? "auto";
                ob["alter_id"] = node.AlterId;
                AttachTls(ob, node);
                AttachTransport(ob, node);
                break;

            case NodeProtocol.Trojan:
                ob["type"] = "trojan";
                ob["server"] = node.Server;
                ob["server_port"] = node.Port;
                ob["password"] = node.Password ?? string.Empty;
                AttachTls(ob, node);
                AttachTransport(ob, node);
                break;

            case NodeProtocol.Shadowsocks:
                ob["type"] = "shadowsocks";
                ob["server"] = node.Server;
                ob["server_port"] = node.Port;
                ob["method"] = node.Method ?? "aes-256-gcm";
                ob["password"] = node.Password ?? string.Empty;
                break;

            case NodeProtocol.Hysteria2:
                ob["type"] = "hysteria2";
                ob["server"] = node.Server;
                ob["server_port"] = node.Port;
                ob["password"] = node.Password ?? string.Empty;
                if (node.UpMbps is > 0) ob["up_mbps"] = node.UpMbps.Value;
                if (node.DownMbps is > 0) ob["down_mbps"] = node.DownMbps.Value;
                if (!string.IsNullOrWhiteSpace(node.ObfsType))
                {
                    ob["obfs"] = new JsonObject
                    {
                        ["type"] = node.ObfsType,
                        ["password"] = node.ObfsPassword ?? string.Empty
                    };
                }
                AttachTls(ob, node, forceTls: true);
                break;

            case NodeProtocol.Tuic:
                ob["type"] = "tuic";
                ob["server"] = node.Server;
                ob["server_port"] = node.Port;
                ob["uuid"] = node.Uuid ?? string.Empty;
                ob["password"] = node.Password ?? string.Empty;
                ob["congestion_control"] = node.CongestionControl ?? "bbr";
                ob["udp_relay_mode"] = node.UdpRelayMode ?? "native";
                AttachTls(ob, node, forceTls: true);
                break;

            case NodeProtocol.AnyTls:
                ob["type"] = "anytls";
                ob["server"] = node.Server;
                ob["server_port"] = node.Port;
                ob["password"] = node.Password ?? string.Empty;
                AttachTls(ob, node, forceTls: true);
                break;

            case NodeProtocol.Socks5:
                ob["type"] = "socks";
                ob["server"] = node.Server;
                ob["server_port"] = node.Port;
                ob["version"] = "5";
                if (!string.IsNullOrWhiteSpace(node.Username)) ob["username"] = node.Username;
                if (!string.IsNullOrWhiteSpace(node.Password)) ob["password"] = node.Password;
                break;

            case NodeProtocol.Http:
                ob["type"] = "http";
                ob["server"] = node.Server;
                ob["server_port"] = node.Port;
                if (!string.IsNullOrWhiteSpace(node.Username)) ob["username"] = node.Username;
                if (!string.IsNullOrWhiteSpace(node.Password)) ob["password"] = node.Password;
                AttachTls(ob, node);
                break;
        }

        if (!string.IsNullOrEmpty(detourTag))
        {
            ob["detour"] = detourTag;
        }

        return ob;
    }

    private static void AttachTls(JsonObject ob, NodeProfile node, bool forceTls = false)
    {
        if (!forceTls && !node.Tls.Enabled && !node.Tls.RealityEnabled) return;

        var tls = new JsonObject
        {
            ["enabled"] = true
        };

        if (!string.IsNullOrWhiteSpace(node.Tls.ServerName))
        {
            tls["server_name"] = node.Tls.ServerName;
        }
        if (node.Tls.Insecure)
        {
            tls["insecure"] = true;
        }
        if (node.Tls.Alpn is { Count: > 0 })
        {
            tls["alpn"] = new JsonArray(node.Tls.Alpn.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray());
        }
        if (!string.IsNullOrWhiteSpace(node.Tls.Fingerprint) &&
            node.Protocol is not NodeProtocol.Hysteria2 and not NodeProtocol.Tuic)
        {
            tls["utls"] = new JsonObject
            {
                ["enabled"] = true,
                ["fingerprint"] = node.Tls.Fingerprint
            };
        }
        if (node.Tls.RealityEnabled)
        {
            var reality = new JsonObject
            {
                ["enabled"] = true,
                ["public_key"] = node.Tls.RealityPublicKey ?? string.Empty
            };
            if (!string.IsNullOrWhiteSpace(node.Tls.RealityShortId))
            {
                reality["short_id"] = node.Tls.RealityShortId;
            }
            tls["reality"] = reality;
        }

        ob["tls"] = tls;
    }

    private static void AttachTransport(JsonObject ob, NodeProfile node)
    {
        var net = node.Transport.Network?.ToLowerInvariant() ?? "tcp";
        if (net is "tcp" or "") return;

        var tr = new JsonObject
        {
            ["type"] = net
        };

        switch (net)
        {
            case "ws":
                if (!string.IsNullOrWhiteSpace(node.Transport.Path)) tr["path"] = node.Transport.Path;
                if (!string.IsNullOrWhiteSpace(node.Transport.Host))
                {
                    tr["headers"] = new JsonObject { ["Host"] = node.Transport.Host };
                }
                else if (node.Transport.Headers is { Count: > 0 })
                {
                    var hdr = new JsonObject();
                    foreach (var kv in node.Transport.Headers) hdr[kv.Key] = kv.Value;
                    tr["headers"] = hdr;
                }
                break;

            case "grpc":
                tr["service_name"] = node.Transport.ServiceName ?? string.Empty;
                break;

            case "httpupgrade":
                if (!string.IsNullOrWhiteSpace(node.Transport.Host)) tr["host"] = node.Transport.Host;
                if (!string.IsNullOrWhiteSpace(node.Transport.Path)) tr["path"] = node.Transport.Path;
                break;

            case "http":
                if (!string.IsNullOrWhiteSpace(node.Transport.Host))
                {
                    tr["host"] = new JsonArray(node.Transport.Host);
                }
                if (!string.IsNullOrWhiteSpace(node.Transport.Path)) tr["path"] = node.Transport.Path;
                break;
        }

        ob["transport"] = tr;
    }

    private static string ToClashMode(RoutingMode mode) => mode switch
    {
        RoutingMode.Global => "global",
        RoutingMode.Direct => "direct",
        _ => "rule"
    };

    private static bool FileExistsIn(string dir, string fileName) =>
        !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, fileName));
}

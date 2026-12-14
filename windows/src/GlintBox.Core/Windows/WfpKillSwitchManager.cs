using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using GlintBox.Core.Models;

namespace GlintBox.Core.Windows;

public sealed class WfpKillSwitchManager : IDisposable
{
    private readonly object _lock = new();
    private IntPtr _engineHandle = IntPtr.Zero;
    private readonly List<ulong> _activeFilterIds = new();
    private bool _subLayerAdded;
    private Guid _subLayerKey = Guid.NewGuid();
    private bool _isActive;
    private KillSwitchScope _activeScope;
    private int _installedFilterCount;

    public bool IsActive { get { lock (_lock) return _isActive; } }
    public KillSwitchScope ActiveScope { get { lock (_lock) return _activeScope; } }
    public int InstalledFilterCount { get { lock (_lock) return _installedFilterCount; } }
    public string? LastError { get; private set; }

    public event Action<string>? LogMessage;

    #region Native Constants & GUIDs

    private const uint RpcCAuthnWinnt = 10;
    private const uint FwpmSessionFlagDynamic = 0x00000001;
    private const uint FwpActionBlock = 0x00001001;
    private const uint FwpActionPermit = 0x00001002;
    private const uint FwpConditionFlagIsLoopback = 0x00000001;

    private const uint FwpEmpty = 0;
    private const uint FwpUint8 = 1;
    private const uint FwpUint16 = 2;
    private const uint FwpUint32 = 3;
    private const uint FwpByteBlobType = 12;
    private const uint FwpV4AddrMask = 256;
    private const uint FwpV6AddrMask = 257;

    private const uint FwpMatchEqual = 0;
    private const uint FwpMatchFlagsAllSet = 6;

    private static readonly Guid FwpmLayerAleAuthConnectV4 = new(0xc38d57d1, 0x05a7, 0x4c33, 0x90, 0x4f, 0x7f, 0xbc, 0xee, 0xe6, 0x0e, 0x82);
    private static readonly Guid FwpmLayerAleAuthConnectV6 = new(0x4a72393b, 0x319f, 0x44bc, 0x84, 0xc3, 0xba, 0x54, 0xdc, 0xb3, 0xb6, 0xb4);
    private static readonly Guid FwpmConditionIpLocalAddress = new(0xd9ee00de, 0xc1ef, 0x4617, 0xbf, 0xe3, 0xff, 0xd8, 0xf5, 0xa0, 0x89, 0x57);
    private static readonly Guid FwpmConditionIpRemoteAddress = new(0xb235ae9a, 0x1d64, 0x49b8, 0xa4, 0x4c, 0x5f, 0xf3, 0xd9, 0x09, 0x50, 0x45);
    private static readonly Guid FwpmConditionIpProtocol = new(0x3971ef2b, 0x623e, 0x4f9a, 0x8c, 0xb1, 0x6e, 0x79, 0xb8, 0x06, 0xb9, 0xa7);
    private static readonly Guid FwpmConditionIpRemotePort = new(0xc35a604d, 0xd22b, 0x4e1a, 0x91, 0xb4, 0x68, 0xf6, 0x74, 0xee, 0x67, 0x4b);
    private static readonly Guid FwpmConditionFlags = new(0x632ce23b, 0x5167, 0x435c, 0x86, 0xd7, 0xe9, 0x03, 0x68, 0x4a, 0xa8, 0x0c);
    private static readonly Guid FwpmConditionAleAppId = new(0xd78e1e87, 0x8644, 0x4ea5, 0x94, 0x37, 0xd8, 0x09, 0xec, 0xef, 0xc9, 0x71);

    #endregion

    #region Native Structs (x64 verified against Windows SDK 10.0.22621.0)

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FwpmDisplayData0
    {
        public IntPtr Name;
        public IntPtr Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpByteBlob
    {
        public uint Size;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpV4AddrAndMask
    {
        public uint Addr;
        public uint Mask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpV6AddrAndMask
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] Addr;
        public byte PrefixLength;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct FwpValue0
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public byte Uint8;
        [FieldOffset(8)] public ushort Uint16;
        [FieldOffset(8)] public uint Uint32;
        [FieldOffset(8)] public IntPtr Ptr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmAction0
    {
        public uint Type;
        public Guid FilterType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmFilterCondition0
    {
        public Guid FieldKey;
        public uint MatchType;
        public FwpValue0 ConditionValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmSession0
    {
        public Guid SessionKey;
        public FwpmDisplayData0 DisplayData;
        public uint Flags;
        public uint TxnWaitTimeoutInMSec;
        public uint ProcessId;
        public IntPtr Sid;
        public IntPtr Username;
        public int KernelMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmSubLayer0
    {
        public Guid SubLayerKey;
        public FwpmDisplayData0 DisplayData;
        public uint Flags;
        public IntPtr ProviderKey;
        public FwpByteBlob ProviderData;
        public ushort Weight;
    }

    [StructLayout(LayoutKind.Explicit, Size = 200)]
    private struct FwpmFilter0
    {
        [FieldOffset(0)] public Guid FilterKey;
        [FieldOffset(16)] public FwpmDisplayData0 DisplayData;
        [FieldOffset(32)] public uint Flags;
        [FieldOffset(40)] public IntPtr ProviderKey;
        [FieldOffset(48)] public FwpByteBlob ProviderData;
        [FieldOffset(64)] public Guid LayerKey;
        [FieldOffset(80)] public Guid SubLayerKey;
        [FieldOffset(96)] public FwpValue0 Weight;
        [FieldOffset(112)] public uint NumFilterConditions;
        [FieldOffset(120)] public IntPtr FilterCondition;
        [FieldOffset(128)] public FwpmAction0 Action;
        [FieldOffset(152)] public ulong RawContext;
        [FieldOffset(168)] public IntPtr Reserved;
        [FieldOffset(176)] public ulong FilterId;
        [FieldOffset(184)] public FwpValue0 EffectiveWeight;
    }

    #endregion

    #region P/Invoke

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineOpen0(
        [MarshalAs(UnmanagedType.LPWStr)] string? serverName,
        uint authnService,
        IntPtr authIdentity,
        ref FwpmSession0 session,
        out IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionBegin0(IntPtr engineHandle, uint flags);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionCommit0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionAbort0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerAdd0(IntPtr engineHandle, ref FwpmSubLayer0 subLayer, IntPtr sd);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerDeleteByKey0(IntPtr engineHandle, ref Guid key);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterAdd0(IntPtr engineHandle, ref FwpmFilter0 filter, IntPtr sd, out ulong id);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterDeleteById0(IntPtr engineHandle, ulong id);

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmGetAppIdFromFileName0(string fileName, out IntPtr appId);

    [DllImport("fwpuclnt.dll")]
    private static extern void FwpmFreeMemory0(ref IntPtr p);

    #endregion

    public bool ApplyPolicy(
        KillSwitchConfig config,
        string? singBoxExePath,
        IEnumerable<string>? protectedClaudeApps = null,
        IEnumerable<IPAddress>? protectedDomainIps = null,
        IEnumerable<(IPAddress Address, byte PrefixLength)>? protectedDomainCidrs = null)
    {
        lock (_lock)
        {
            if (!config.Enabled)
            {
                DisableInternal();
                return true;
            }

            try
            {
                EnsureEngineOpen();
                ClearActiveFiltersInternal();

                var rc = FwpmTransactionBegin0(_engineHandle, 0);
                if (rc != 0) throw CreateWfpException("FwpmTransactionBegin0", rc);

                try
                {
                    EnsureSubLayerAdded();

                    // Always permit loopback (allows local System Proxy 127.0.0.1:port)
                    AddLoopbackPermit(FwpmLayerAleAuthConnectV4, "Permit Loopback v4");
                    AddLoopbackPermit(FwpmLayerAleAuthConnectV6, "Permit Loopback v6");

                    // Always permit GlintBox TUN interface local source IP (traffic inside TUN is handled by sing-box)
                    AddLocalIpPermitV4(IPAddress.Parse("172.19.0.1"), 32, "Permit GlintBox TUN v4");
                    AddLocalIpPermitV6(IPAddress.Parse("fdfe:dcba:9876::1"), 128, "Permit GlintBox TUN v6");

                    // Always permit sing-box.exe itself so proxy tunnels stay alive
                    if (!string.IsNullOrWhiteSpace(singBoxExePath) && File.Exists(singBoxExePath))
                    {
                        AddAppPermit(singBoxExePath, "Permit sing-box core");
                    }

                    // Permit self process so GlintBox UI/API probes & Clash API keep working
                    var selfExe = Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe))
                    {
                        AddAppPermit(selfExe, "Permit GlintBox UI");
                        var remoteHostExe = Path.Combine(Path.GetDirectoryName(selfExe) ?? string.Empty, "GlintBox.RemoteHost.exe");
                        if (File.Exists(remoteHostExe))
                        {
                            AddAppPermit(remoteHostExe, "Permit GlintBox RemoteHost");
                        }
                    }

                    switch (config.Scope)
                    {
                        case KillSwitchScope.Global:
                            if (config.AllowLan)
                            {
                                AddLanPermits();
                            }
                            if (config.AllowDhcp)
                            {
                                AddDhcpPermit();
                            }
                            AddBlockAll(FwpmLayerAleAuthConnectV4, "Global Block All v4");
                            AddBlockAll(FwpmLayerAleAuthConnectV6, "Global Block All v6");
                            break;

                        case KillSwitchScope.SpecificApps:
                            foreach (var appPath in config.ProtectedAppPaths.Distinct(StringComparer.OrdinalIgnoreCase))
                            {
                                if (File.Exists(appPath))
                                {
                                    AddAppBlock(appPath, $"Block direct exit: {Path.GetFileName(appPath)}");
                                }
                            }
                            break;

                        case KillSwitchScope.SpecificDomainsOrClaude:
                            var apps = config.ProtectedAppPaths
                                .Concat(protectedClaudeApps ?? Array.Empty<string>())
                                .Distinct(StringComparer.OrdinalIgnoreCase);

                            foreach (var appPath in apps)
                            {
                                if (File.Exists(appPath))
                                {
                                    AddAppBlock(appPath, $"Block Claude/Protected App direct exit: {Path.GetFileName(appPath)}");
                                }
                            }

                            var cidrTargets = new HashSet<(IPAddress Address, byte PrefixLength)>();
                            if (protectedDomainIps is not null)
                            {
                                foreach (var ip in protectedDomainIps)
                                {
                                    byte defaultPrefix = ip.AddressFamily == AddressFamily.InterNetwork ? (byte)32 : (byte)128;
                                    cidrTargets.Add((ip, defaultPrefix));
                                }
                            }
                            if (protectedDomainCidrs is not null)
                            {
                                foreach (var item in protectedDomainCidrs)
                                {
                                    cidrTargets.Add(item);
                                }
                            }
                            foreach (var (ip, prefix) in cidrTargets)
                            {
                                AddRemoteIpCidrBlock(ip, prefix, $"Block Protected Target {ip}/{prefix}");
                            }
                            break;
                    }

                    rc = FwpmTransactionCommit0(_engineHandle);
                    if (rc != 0) throw CreateWfpException("FwpmTransactionCommit0", rc);

                    _isActive = true;
                    _activeScope = config.Scope;
                    _installedFilterCount = _activeFilterIds.Count;
                    LastError = null;
                    LogMessage?.Invoke($"WFP 断网保护已启用 (模式: {config.Scope}，活跃规则数: {_installedFilterCount}，动态会话，退出自动解除)");
                    return true;
                }
                catch
                {
                    FwpmTransactionAbort0(_engineHandle);
                    throw;
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _isActive = false;
                _installedFilterCount = 0;
                LogMessage?.Invoke($"WFP 断网保护应用失败: {ex.Message}");
                return false;
            }
        }
    }

    public void Disable()
    {
        lock (_lock)
        {
            DisableInternal();
        }
    }

    private void DisableInternal()
    {
        try
        {
            if (_engineHandle != IntPtr.Zero)
            {
                ClearActiveFiltersInternal();
                if (_subLayerAdded)
                {
                    var key = _subLayerKey;
                    FwpmSubLayerDeleteByKey0(_engineHandle, ref key);
                    _subLayerAdded = false;
                }
                FwpmEngineClose0(_engineHandle);
                _engineHandle = IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            LogMessage?.Invoke($"清理 WFP 会话异常: {ex.Message}");
        }
        finally
        {
            _activeFilterIds.Clear();
            _isActive = false;
            _installedFilterCount = 0;
            LastError = null;
        }
    }

    private void EnsureEngineOpen()
    {
        if (_engineHandle != IntPtr.Zero) return;

        var allocs = new List<IntPtr>();
        try
        {
            _subLayerKey = Guid.NewGuid();
            var session = new FwpmSession0
            {
                SessionKey = Guid.NewGuid(),
                DisplayData = CreateDisplayData("GlintBox KillSwitch", "GlintBox Dynamic Kill Switch Session", allocs),
                Flags = FwpmSessionFlagDynamic
            };

            var rc = FwpmEngineOpen0(null, RpcCAuthnWinnt, IntPtr.Zero, ref session, out _engineHandle);
            if (rc != 0 || _engineHandle == IntPtr.Zero)
            {
                throw CreateWfpException("FwpmEngineOpen0", rc);
            }
        }
        finally
        {
            FreeAll(allocs);
        }
    }

    private void EnsureSubLayerAdded()
    {
        if (_subLayerAdded) return;
        var allocs = new List<IntPtr>();
        try
        {
            var sub = new FwpmSubLayer0
            {
                SubLayerKey = _subLayerKey,
                DisplayData = CreateDisplayData("GlintBox SubLayer", "GlintBox KillSwitch SubLayer", allocs),
                Weight = 0x7FFF
            };
            var rc = FwpmSubLayerAdd0(_engineHandle, ref sub, IntPtr.Zero);
            // 0x80320009 = FWP_E_ALREADY_EXISTS
            if (rc != 0 && rc != 0x80320009)
            {
                throw CreateWfpException("FwpmSubLayerAdd0", rc);
            }
            _subLayerAdded = true;
        }
        finally
        {
            FreeAll(allocs);
        }
    }

    private void ClearActiveFiltersInternal()
    {
        if (_engineHandle == IntPtr.Zero || _activeFilterIds.Count == 0) return;

        var rc = FwpmTransactionBegin0(_engineHandle, 0);
        if (rc != 0) return;

        try
        {
            foreach (var id in _activeFilterIds)
            {
                FwpmFilterDeleteById0(_engineHandle, id);
            }
            FwpmTransactionCommit0(_engineHandle);
        }
        catch
        {
            FwpmTransactionAbort0(_engineHandle);
        }
        finally
        {
            _activeFilterIds.Clear();
        }
    }

    private void AddLoopbackPermit(Guid layer, string name)
    {
        var cond = new FwpmFilterCondition0
        {
            FieldKey = FwpmConditionFlags,
            MatchType = FwpMatchFlagsAllSet,
            ConditionValue = new FwpValue0 { Type = FwpUint32, Uint32 = FwpConditionFlagIsLoopback }
        };
        AddFilter(layer, FwpActionPermit, 15, name, new[] { cond });
    }

    private void AddLocalIpPermitV4(IPAddress ip, byte prefixLen, string name)
    {
        var allocs = new List<IntPtr>();
        try
        {
            var cond = new FwpmFilterCondition0
            {
                FieldKey = FwpmConditionIpLocalAddress,
                MatchType = FwpMatchEqual,
                ConditionValue = CreateV4AddrMaskValue(ip, prefixLen, allocs)
            };
            AddFilter(FwpmLayerAleAuthConnectV4, FwpActionPermit, 15, name, new[] { cond });
        }
        finally
        {
            FreeAll(allocs);
        }
    }

    private void AddLocalIpPermitV6(IPAddress ip, byte prefixLen, string name)
    {
        var allocs = new List<IntPtr>();
        try
        {
            var cond = new FwpmFilterCondition0
            {
                FieldKey = FwpmConditionIpLocalAddress,
                MatchType = FwpMatchEqual,
                ConditionValue = CreateV6AddrMaskValue(ip, prefixLen, allocs)
            };
            AddFilter(FwpmLayerAleAuthConnectV6, FwpActionPermit, 15, name, new[] { cond });
        }
        finally
        {
            FreeAll(allocs);
        }
    }

    private void AddLanPermits()
    {
        string[] v4Cidrs = { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "224.0.0.0/4", "255.255.255.255/32" };
        foreach (var cidr in v4Cidrs)
        {
            var parts = cidr.Split('/');
            var ip = IPAddress.Parse(parts[0]);
            var prefix = byte.Parse(parts[1]);
            var allocs = new List<IntPtr>();
            try
            {
                var cond = new FwpmFilterCondition0
                {
                    FieldKey = FwpmConditionIpRemoteAddress,
                    MatchType = FwpMatchEqual,
                    ConditionValue = CreateV4AddrMaskValue(ip, prefix, allocs)
                };
                AddFilter(FwpmLayerAleAuthConnectV4, FwpActionPermit, 12, $"Permit LAN {cidr}", new[] { cond });
            }
            finally { FreeAll(allocs); }
        }

        string[] v6Cidrs = { "fc00::/7", "fe80::/10", "ff00::/8" };
        foreach (var cidr in v6Cidrs)
        {
            var parts = cidr.Split('/');
            var ip = IPAddress.Parse(parts[0]);
            var prefix = byte.Parse(parts[1]);
            var allocs = new List<IntPtr>();
            try
            {
                var cond = new FwpmFilterCondition0
                {
                    FieldKey = FwpmConditionIpRemoteAddress,
                    MatchType = FwpMatchEqual,
                    ConditionValue = CreateV6AddrMaskValue(ip, prefix, allocs)
                };
                AddFilter(FwpmLayerAleAuthConnectV6, FwpActionPermit, 12, $"Permit LAN {cidr}", new[] { cond });
            }
            finally { FreeAll(allocs); }
        }
    }

    private void AddDhcpPermit()
    {
        var c1 = new FwpmFilterCondition0
        {
            FieldKey = FwpmConditionIpProtocol,
            MatchType = FwpMatchEqual,
            ConditionValue = new FwpValue0 { Type = FwpUint8, Uint8 = 17 } // UDP
        };
        var c2 = new FwpmFilterCondition0
        {
            FieldKey = FwpmConditionIpRemotePort,
            MatchType = FwpMatchEqual,
            ConditionValue = new FwpValue0 { Type = FwpUint16, Uint16 = 67 }
        };
        AddFilter(FwpmLayerAleAuthConnectV4, FwpActionPermit, 12, "Permit DHCP Outbound", new[] { c1, c2 });
    }

    private void AddAppPermit(string exePath, string name) => AddAppRule(exePath, FwpActionPermit, 15, name);
    private void AddAppBlock(string exePath, string name) => AddAppRule(exePath, FwpActionBlock, 5, name);

    private void AddAppRule(string exePath, uint action, byte weight, string name)
    {
        IntPtr appIdPtr = IntPtr.Zero;
        var rc = FwpmGetAppIdFromFileName0(exePath, out appIdPtr);
        if (rc != 0 || appIdPtr == IntPtr.Zero)
        {
            LogMessage?.Invoke($"无法解析应用 AppId ({exePath}): 0x{rc:X8}");
            return;
        }

        try
        {
            var cond = new FwpmFilterCondition0
            {
                FieldKey = FwpmConditionAleAppId,
                MatchType = FwpMatchEqual,
                ConditionValue = new FwpValue0 { Type = FwpByteBlobType, Ptr = appIdPtr }
            };
            AddFilter(FwpmLayerAleAuthConnectV4, action, weight, $"{name} (v4)", new[] { cond });
            AddFilter(FwpmLayerAleAuthConnectV6, action, weight, $"{name} (v6)", new[] { cond });
        }
        finally
        {
            FwpmFreeMemory0(ref appIdPtr);
        }
    }

    private void AddRemoteIpCidrBlock(IPAddress ip, byte prefixLength, string name)
    {
        var allocs = new List<IntPtr>();
        try
        {
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var clampedPrefix = Math.Min(prefixLength, (byte)32);
                var cond = new FwpmFilterCondition0
                {
                    FieldKey = FwpmConditionIpRemoteAddress,
                    MatchType = FwpMatchEqual,
                    ConditionValue = CreateV4AddrMaskValue(ip, clampedPrefix, allocs)
                };
                AddFilter(FwpmLayerAleAuthConnectV4, FwpActionBlock, 5, name, new[] { cond });
            }
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var clampedPrefix = Math.Min(prefixLength, (byte)128);
                var cond = new FwpmFilterCondition0
                {
                    FieldKey = FwpmConditionIpRemoteAddress,
                    MatchType = FwpMatchEqual,
                    ConditionValue = CreateV6AddrMaskValue(ip, clampedPrefix, allocs)
                };
                AddFilter(FwpmLayerAleAuthConnectV6, FwpActionBlock, 5, name, new[] { cond });
            }
        }
        finally
        {
            FreeAll(allocs);
        }
    }

    private void AddBlockAll(Guid layer, string name)
    {
        AddFilter(layer, FwpActionBlock, 1, name, Array.Empty<FwpmFilterCondition0>());
    }

    private void AddFilter(Guid layer, uint actionType, byte weightVal, string name, FwpmFilterCondition0[] conditions)
    {
        var allocs = new List<IntPtr>();
        try
        {
            IntPtr condPtr = IntPtr.Zero;
            if (conditions.Length > 0)
            {
                var condSize = Marshal.SizeOf<FwpmFilterCondition0>();
                condPtr = Marshal.AllocHGlobal(condSize * conditions.Length);
                allocs.Add(condPtr);
                for (var i = 0; i < conditions.Length; i++)
                {
                    Marshal.StructureToPtr(conditions[i], IntPtr.Add(condPtr, i * condSize), false);
                }
            }

            var filter = new FwpmFilter0
            {
                FilterKey = Guid.NewGuid(),
                DisplayData = CreateDisplayData(name, "GlintBox KillSwitch Filter", allocs),
                LayerKey = layer,
                SubLayerKey = _subLayerKey,
                Weight = new FwpValue0 { Type = FwpUint8, Uint8 = weightVal },
                NumFilterConditions = (uint)conditions.Length,
                FilterCondition = condPtr,
                Action = new FwpmAction0 { Type = actionType }
            };

            var rc = FwpmFilterAdd0(_engineHandle, ref filter, IntPtr.Zero, out var id);
            if (rc != 0)
            {
                throw CreateWfpException($"FwpmFilterAdd0({name})", rc);
            }
            _activeFilterIds.Add(id);
        }
        finally
        {
            FreeAll(allocs);
        }
    }

    private static FwpmDisplayData0 CreateDisplayData(string name, string desc, List<IntPtr> allocs)
    {
        var nPtr = Marshal.StringToHGlobalUni(name);
        var dPtr = Marshal.StringToHGlobalUni(desc);
        allocs.Add(nPtr);
        allocs.Add(dPtr);
        return new FwpmDisplayData0 { Name = nPtr, Description = dPtr };
    }

    private static FwpValue0 CreateV4AddrMaskValue(IPAddress ip, byte prefixLen, List<IntPtr> allocs)
    {
        var bytes = ip.GetAddressBytes();
        uint hostOrderIp = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        uint hostOrderMask = prefixLen == 0 ? 0u : 0xFFFFFFFFu << (32 - prefixLen);

        var s = new FwpV4AddrAndMask { Addr = hostOrderIp, Mask = hostOrderMask };
        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<FwpV4AddrAndMask>());
        Marshal.StructureToPtr(s, ptr, false);
        allocs.Add(ptr);
        return new FwpValue0 { Type = FwpV4AddrMask, Ptr = ptr };
    }

    private static FwpValue0 CreateV6AddrMaskValue(IPAddress ip, byte prefixLen, List<IntPtr> allocs)
    {
        var s = new FwpV6AddrAndMask { Addr = ip.GetAddressBytes(), PrefixLength = prefixLen };
        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<FwpV6AddrAndMask>());
        Marshal.StructureToPtr(s, ptr, false);
        allocs.Add(ptr);
        return new FwpValue0 { Type = FwpV6AddrMask, Ptr = ptr };
    }

    private static void FreeAll(List<IntPtr> allocs)
    {
        foreach (var p in allocs)
        {
            if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
        }
    }

    private static InvalidOperationException CreateWfpException(string api, uint code) =>
        new($"{api} 返回 WFP 错误码 0x{code:X8}");

    public void Dispose()
    {
        Disable();
    }
}

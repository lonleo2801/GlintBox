using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using GlintBox.Core.Models;

namespace GlintBox.Core.Windows;

public static class PortConflictChecker
{
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved = 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public int OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public int OwningPid;
    }

    public static PortConflictResult CheckTcpPort(int port, int? ignorePid = null)
    {
        var listeners = GetTcpListeners();
        var conflict = listeners.FirstOrDefault(x => x.Port == port && (!ignorePid.HasValue || x.Pid != ignorePid.Value));

        if (conflict.Port == 0)
        {
            return new PortConflictResult
            {
                Port = port,
                IsInUse = false,
                SuggestedPort = port
            };
        }

        string? procName = null;
        try
        {
            using var proc = Process.GetProcessById(conflict.Pid);
            procName = proc.ProcessName;
        }
        catch
        {
            procName = $"PID {conflict.Pid}";
        }

        var usedPorts = listeners.Select(l => l.Port).ToHashSet();
        var suggested = port + 1;
        while (usedPorts.Contains(suggested) && suggested < 65535)
        {
            suggested++;
        }

        return new PortConflictResult
        {
            Port = port,
            IsInUse = true,
            OwningPid = conflict.Pid,
            OwningProcessName = procName,
            SuggestedPort = suggested
        };
    }

    public static int FindFreePort(int preferredStart = 18000)
    {
        var used = IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners()
            .Select(ep => ep.Port)
            .ToHashSet();

        for (var p = preferredStart; p < 65000; p++)
        {
            if (!used.Contains(p))
            {
                return p;
            }
        }
        return 0;
    }

    private static List<(int Port, int Pid)> GetTcpListeners()
    {
        var result = new List<(int Port, int Pid)>();
        CollectV4(result);
        CollectV6(result);
        return result;
    }

    private static void CollectV4(List<(int Port, int Pid)> list)
    {
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, true, AfInet, TcpTableOwnerPidListener);
        if (size <= 0) return;

        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, true, AfInet, TcpTableOwnerPidListener) != 0)
                return;

            var count = Marshal.ReadInt32(buf);
            var rowPtr = IntPtr.Add(buf, 4);
            var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                var port = IPAddress.NetworkToHostOrder((short)(row.LocalPort & 0xFFFF)) & 0xFFFF;
                list.Add((port, row.OwningPid));
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void CollectV6(List<(int Port, int Pid)> list)
    {
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, true, AfInet6, TcpTableOwnerPidListener);
        if (size <= 0) return;

        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, true, AfInet6, TcpTableOwnerPidListener) != 0)
                return;

            var count = Marshal.ReadInt32(buf);
            var rowPtr = IntPtr.Add(buf, 4);
            var rowSize = Marshal.SizeOf<MibTcp6RowOwnerPid>();
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcp6RowOwnerPid>(rowPtr);
                var port = IPAddress.NetworkToHostOrder((short)(row.LocalPort & 0xFFFF)) & 0xFFFF;
                list.Add((port, row.OwningPid));
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}

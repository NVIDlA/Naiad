using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Tideway.Core.Interfaces;
using Tideway.Core.Models;

namespace Tideway.Infrastructure.Windows;

public sealed class TcpTableProcessResolver : IProcessResolver
{
    private const int AF_INET = 2;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private readonly Dictionary<(int LocalPort, int RemotePort), int> _frameTcpMap = new();
    private readonly Dictionary<int, (ProcessInfo Info, DateTimeOffset ExpiresAt)> _portCache = new();
    private readonly ConcurrentDictionary<string, (string? ProductName, string? Publisher)> _fileMetaCache = new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint dwState;
        public uint dwLocalAddr;
        public uint dwLocalPort;
        public uint dwRemoteAddr;
        public uint dwRemotePort;
        public uint dwOwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        StringBuilder lpExeName,
        ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public void BeginFrame()
    {
        _frameTcpMap.Clear();
        RefreshIpv4TcpTable();

        // 定期清理过期端口缓存（10秒 TTL）
        if (_portCache.Count > 512)
        {
            var now = DateTimeOffset.UtcNow;
            var expired = _portCache.Where(kv => kv.Value.ExpiresAt < now).Select(kv => kv.Key).ToList();
            foreach (var key in expired) _portCache.Remove(key);
        }
    }

    public ProcessInfo? ResolveFromConnection(MihomoConnectionMetadata metadata)
    {
        // 第一层：Mihomo 已直接返回进程路径/名称
        if (!string.IsNullOrWhiteSpace(metadata.ProcessPath))
        {
            return ResolveFromPath(metadata.ProcessPath);
        }

        if (!string.IsNullOrWhiteSpace(metadata.Process))
        {
            return new ProcessInfo(0, metadata.Process, null);
        }

        // 第二层兜底：通过本机回环源端口反查系统 TCP 表获取真实 PID 与 exe 路径
        if (!int.TryParse(metadata.SourcePort, out var srcPort) || srcPort <= 0)
        {
            return null;
        }

        if (metadata.SourceIP is not ("127.0.0.1" or "::1" or "localhost" or ""))
        {
            return null;
        }

        int.TryParse(metadata.InboundPort, out var inboundPort);

        int pid = 0;
        if (inboundPort > 0 && _frameTcpMap.TryGetValue((srcPort, inboundPort), out var exactPid))
        {
            pid = exactPid;
        }
        else
        {
            // 若远端端口未完全匹配，尝试按本地源端口查找
            foreach (var kv in _frameTcpMap)
            {
                if (kv.Key.LocalPort == srcPort)
                {
                    pid = kv.Value;
                    break;
                }
            }
        }

        if (pid > 0)
        {
            var info = ResolveFromPid(pid);
            if (info is not null)
            {
                _portCache[srcPort] = (info, DateTimeOffset.UtcNow.AddSeconds(10));
                return info;
            }
        }

        if (_portCache.TryGetValue(srcPort, out var cached) && cached.ExpiresAt >= DateTimeOffset.UtcNow)
        {
            return cached.Info;
        }

        return null;
    }

    public ProcessInfo? ResolveFromPath(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        var fileName = Path.GetFileName(exePath);
        var (product, publisher) = GetFileVersionMetadata(exePath);
        return new ProcessInfo(0, fileName, exePath, product, publisher);
    }

    private ProcessInfo? ResolveFromPid(int pid)
    {
        if (pid <= 4)
        {
            return new ProcessInfo(pid, "System", null, "Windows System", "Microsoft Corporation");
        }

        string? exePath = null;
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle != IntPtr.Zero)
        {
            try
            {
                var sb = new StringBuilder(1024);
                int len = sb.Capacity;
                if (QueryFullProcessImageNameW(handle, 0, sb, ref len))
                {
                    exePath = sb.ToString();
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var (product, publisher) = GetFileVersionMetadata(exePath);
            return new ProcessInfo(pid, Path.GetFileName(exePath), exePath, product, publisher);
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return new ProcessInfo(pid, proc.ProcessName + ".exe", null);
        }
        catch
        {
            return null;
        }
    }

    private (string? ProductName, string? Publisher) GetFileVersionMetadata(string exePath)
    {
        return _fileMetaCache.GetOrAdd(exePath, path =>
        {
            try
            {
                if (!File.Exists(path)) return (null, null);
                var fvi = FileVersionInfo.GetVersionInfo(path);
                var name = !string.IsNullOrWhiteSpace(fvi.FileDescription)
                    ? fvi.FileDescription.Trim()
                    : !string.IsNullOrWhiteSpace(fvi.ProductName)
                        ? fvi.ProductName.Trim()
                        : null;
                var company = !string.IsNullOrWhiteSpace(fvi.CompanyName) ? fvi.CompanyName.Trim() : null;
                return (name, company);
            }
            catch
            {
                return (null, null);
            }
        });
    }

    private void RefreshIpv4TcpTable()
    {
        int bufferSize = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        if (bufferSize <= 0) return;

        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            var ret = GetExtendedTcpTable(buffer, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (ret != 0) return;

            int rowCount = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
            var rowPtr = IntPtr.Add(buffer, 4);

            for (int i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);

                var localPort = (int)(((row.dwLocalPort & 0xFF) << 8) | ((row.dwLocalPort >> 8) & 0xFF));
                var remotePort = (int)(((row.dwRemotePort & 0xFF) << 8) | ((row.dwRemotePort >> 8) & 0xFF));
                var pid = (int)row.dwOwningPid;
                if (localPort > 0 && pid > 0)
                {
                    _frameTcpMap[(localPort, remotePort)] = pid;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}

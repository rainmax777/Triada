using System.Runtime.InteropServices;

namespace Triada.Api;

/// <summary>
/// Показатели всей машины: время с момента включения, загрузка процессора и память.
/// На Windows — через kernel32; на других системах доступно только время работы.
/// </summary>
public static class MachineStats
{
    public sealed record Snapshot(
        long UptimeSeconds,
        double? CpuPercent,
        long MemoryTotalBytes,
        long MemoryFreeBytes,
        int MemoryLoadPercent);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public ulong Ticks => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    private static readonly object Lock = new();
    private static DateTime _sampledAt = DateTime.MinValue;
    private static ulong _idle;
    private static ulong _kernel;
    private static ulong _user;

    public static Snapshot Read()
    {
        var uptime = UptimeSeconds();
        if (!OperatingSystem.IsWindows())
            return new Snapshot(uptime, null, 0, 0, 0);

        var memory = ReadMemory();
        return new Snapshot(uptime, CpuPercent(), memory.Total, memory.Free, memory.Load);
    }

    /// <summary>Секунды с момента загрузки компьютера (сбрасываются при выключении/перезагрузке).</summary>
    private static long UptimeSeconds()
    {
        try
        {
            var ms = OperatingSystem.IsWindows()
                ? GetTickCount64()
                : (ulong)Math.Max(0L, Environment.TickCount64);
            return (long)(ms / 1000);
        }
        catch
        {
            return Math.Max(0L, Environment.TickCount64) / 1000;
        }
    }

    /// <summary>Загрузка процессора всей машины за интервал между запросами мониторинга.</summary>
    private static double? CpuPercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
        var at = DateTime.UtcNow;

        lock (Lock)
        {
            var span = at - _sampledAt;
            if (_sampledAt != DateTime.MinValue && span.TotalMilliseconds is >= 200 and <= 60000)
            {
                var share = Share(idle.Ticks - _idle, kernel.Ticks - _kernel, user.Ticks - _user);
                _sampledAt = at;
                _idle = idle.Ticks;
                _kernel = kernel.Ticks;
                _user = user.Ticks;
                if (share is not null) return share;
            }
            _sampledAt = at;
            _idle = idle.Ticks;
            _kernel = kernel.Ticks;
            _user = user.Ticks;
        }

        // первый запрос после запуска: меряем короткий интервал, чтобы не показывать ноль
        Thread.Sleep(200);
        if (!GetSystemTimes(out var idle2, out var kernel2, out var user2)) return null;
        var sample = Share(idle2.Ticks - idle.Ticks, kernel2.Ticks - kernel.Ticks, user2.Ticks - user.Ticks);
        lock (Lock)
        {
            _sampledAt = DateTime.UtcNow;
            _idle = idle2.Ticks;
            _kernel = kernel2.Ticks;
            _user = user2.Ticks;
        }
        return sample;
    }

    /// <summary>Доля занятого времени: kernel уже включает idle.</summary>
    private static double? Share(ulong idleDelta, ulong kernelDelta, ulong userDelta)
    {
        var total = kernelDelta + userDelta;
        if (total == 0) return null;
        var busy = total > idleDelta ? total - idleDelta : 0;
        return Math.Round(Math.Clamp(busy * 100.0 / total, 0, 100), 1);
    }

    private static (long Total, long Free, int Load) ReadMemory()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) return (0, 0, 0);
            return ((long)Math.Min(status.TotalPhys, long.MaxValue),
                (long)Math.Min(status.AvailPhys, long.MaxValue),
                (int)status.MemoryLoad);
        }
        catch
        {
            return (0, 0, 0);
        }
    }
}

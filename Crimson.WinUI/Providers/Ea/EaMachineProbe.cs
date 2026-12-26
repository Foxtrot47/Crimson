using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Crimson.Providers.Ea;

public sealed class EaMachineProbe : IEaMachineProbe, IEaLicenseMachine
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private EaMachineInputs? _inputs;
    private const string CimScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $board = Get-CimInstance Win32_BaseBoard | Select-Object -First 1
        $bios = Get-CimInstance Win32_BIOS | Select-Object -First 1
        $video = Get-CimInstance Win32_VideoController | Select-Object -First 1
        $disk = Get-CimInstance Win32_DiskDrive | Select-Object -First 1
        @{
          boardManufacturer = $board.Manufacturer
          boardSerial = $board.SerialNumber
          biosManufacturer = $bios.Manufacturer
          biosSerial = $bios.SerialNumber
          videoId = $video.PNPDeviceID
          diskSerial = $disk.SerialNumber
        } | ConvertTo-Json -Compress
        """;

    public async Task<EaMachineInputs> CollectAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_inputs is not null) return _inputs;
            using var json = JsonDocument.Parse(await EaWindows.PowerShell(CimScript, cancellationToken));
            var root = json.RootElement;
            var vendor = X86Base.CpuId(0, 0);
            var features = X86Base.CpuId(1, 0);
            if (!GetVolumeInformation(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!,
                null, 0, out var volume, out _, out _, null, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return _inputs = new EaMachineInputs(
                EaApi.Text(root, "boardManufacturer") ?? "", EaApi.Text(root, "boardSerial") ?? "",
                EaApi.Text(root, "biosManufacturer") ?? "", EaApi.Text(root, "biosSerial") ?? "", volume,
                EaApi.Text(root, "videoId") ?? "", CpuText([vendor.Ebx, vendor.Edx, vendor.Ecx]),
                unchecked((uint)features.Edx), unchecked((uint)features.Eax), CpuBrand(), EaApi.Text(root, "diskSerial") ?? "",
                NetworkInterface.GetAllNetworkInterfaces().Select(adapter =>
                    new EaAdapterAddress((int)adapter.NetworkInterfaceType, adapter.GetPhysicalAddress().GetAddressBytes())).ToArray());
        }
        finally { _gate.Release(); }
    }

    public async Task<string> GetLicenseMachineHash(string contentId, CancellationToken ct)
    {
        var inputs = await CollectAsync(ct);
        if (contentId == EaLaunch.BfnContentId) return Convert.ToHexStringLower(SHA1.HashData(EaPcSign.BuildFingerprint(inputs)));
        if (contentId != EaLaunch.MohpaContentId) throw new NotSupportedException("Unknown EA license machine binding.");
        static string Bound(string value, int capacity) => value.Length >= capacity ? value[..(capacity - 1)] : value;
        var prefix = string.Join(';', Bound(inputs.BaseboardManufacturer, 100), Bound(inputs.BaseboardSerial, 100),
            Bound(inputs.BiosManufacturer, 100), Bound(inputs.BiosSerial, 50)) + ";";
        var features = X86Base.CpuId(1, 0);
        var display = PrimaryDisplayId();
        var suffix = FormattableString.Invariant(
            $"{inputs.SystemVolumeSerial:x};{display};{inputs.CpuVendor};{inputs.CpuidLeaf1Edx:x};{unchecked((uint)features.Ecx):x};{inputs.CpuBrand};");
        var bytes = EaPcSign.EncodeLegacyUtf8(prefix).Concat(Encoding.Latin1.GetBytes(suffix)).ToArray();
        return string.Concat(SHA1.HashData(bytes).Select(value => value.ToString("x", CultureInfo.InvariantCulture)));
    }

    private static string CpuBrand()
    {
        if (unchecked((uint)X86Base.CpuId(unchecked((int)0x80000000), 0).Eax) < 0x80000004) return "";
        return CpuText(Enumerable.Range(0, 3).SelectMany(index =>
        {
            var registers = X86Base.CpuId(unchecked((int)(0x80000002u + index)), 0);
            return new[] { registers.Eax, registers.Ebx, registers.Ecx, registers.Edx };
        }).ToArray());
    }
    private static string CpuText(int[] registers)
    {
        var bytes = new byte[registers.Length * 4];
        for (var index = 0; index < registers.Length; index++)
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(index * 4), registers[index]);
        return Encoding.Latin1.GetString(bytes).Split('\0')[0];
    }
    private static string PrimaryDisplayId()
    {
        for (uint index = 0; index < 256; index++)
        {
            var display = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(null, index, ref display, 0)) break;
            if ((display.State & 4) != 0) return display.DeviceId ?? "";
        }
        return "";
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint State;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }
    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesA", CharSet = CharSet.Ansi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice display, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(string root, StringBuilder? name, uint nameSize, out uint serial,
        out uint maximumComponentLength, out uint flags, StringBuilder? fileSystem, uint fileSystemSize);
}

internal static class EaWindows
{
    internal static async Task<string> PowerShell(string script, CancellationToken ct, string? file = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(argument);
        // Started from a PowerShell 7 terminal, Crimson inherits module paths whose modules Windows PowerShell cannot load.
        // Without the variable it uses its own.
        start.Environment.Remove("PSModulePath");
        if (file is not null) start.Environment["CRIMSON_EA_FILE"] = file;
        using var process = Process.Start(start) ?? throw new IOException("The Windows EA prerequisite could not start.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await error;
            if (process.ExitCode != 0) throw new IOException("The Windows EA prerequisite failed.");
            var result = await output;
            if (result.Length > 65536) throw new InvalidDataException("The Windows EA prerequisite returned too much data.");
            return result.Trim();
        }
        catch (Exception error)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync(CancellationToken.None);
            // Not a cancellation or a network timeout, which callers would report as such.
            if (error is OperationCanceledException && !ct.IsCancellationRequested)
                throw new IOException("The Windows EA prerequisite timed out.");
            throw;
        }
    }
}

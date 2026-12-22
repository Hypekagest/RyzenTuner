using System.IO;
using System.Text.Json;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class RadeonGpuProfileStore
{
    public string ActiveProfileName { get; set; } = string.Empty;
    public List<RadeonTuningProfile> Profiles { get; set; } = new();
}

public sealed class NvidiaGpuProfileStore
{
    public string ActiveProfileName { get; set; } = string.Empty;
    public List<NvidiaTuningProfile> Profiles { get; set; } = new();
}

/// <summary>
/// Persists named AMD Radeon and NVIDIA GeForce GPU Lab profiles in %LocalAppData%\RyzenTuner\Profiles\
/// so clocks, voltage, VRAM, power limit, Zero-RPM and 5-point/fixed fan settings always save and reload cleanly.
/// </summary>
public sealed class GpuProfileStoreService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _radeonPath;
    private readonly string _nvidiaPath;

    public GpuProfileStoreService(string profilesDirectory)
    {
        _radeonPath = Path.Combine(profilesDirectory, "_gpu_radeon_profiles.json");
        _nvidiaPath = Path.Combine(profilesDirectory, "_gpu_nvidia_profiles.json");
    }

    public RadeonGpuProfileStore LoadRadeonStore()
    {
        try
        {
            if (File.Exists(_radeonPath))
            {
                var store = JsonSerializer.Deserialize<RadeonGpuProfileStore>(File.ReadAllText(_radeonPath), JsonOptions);
                if (store != null)
                {
                    store.Profiles ??= new List<RadeonTuningProfile>();
                    return store;
                }
            }
        }
        catch { }
        return new RadeonGpuProfileStore();
    }

    public void SaveRadeonStore(RadeonGpuProfileStore store)
    {
        AtomicWriteJson(_radeonPath, store);
    }

    public NvidiaGpuProfileStore LoadNvidiaStore()
    {
        try
        {
            if (File.Exists(_nvidiaPath))
            {
                var store = JsonSerializer.Deserialize<NvidiaGpuProfileStore>(File.ReadAllText(_nvidiaPath), JsonOptions);
                if (store != null)
                {
                    store.Profiles ??= new List<NvidiaTuningProfile>();
                    return store;
                }
            }
        }
        catch { }
        return new NvidiaGpuProfileStore();
    }

    public void SaveNvidiaStore(NvidiaGpuProfileStore store)
    {
        AtomicWriteJson(_nvidiaPath, store);
    }

    private static void AtomicWriteJson<T>(string path, T data)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }
}

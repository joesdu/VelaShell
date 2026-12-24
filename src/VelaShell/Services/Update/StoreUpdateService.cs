using System.Text.Json;
using VelaShell.Infrastructure.Persistence;
#if WINDOWS
using Windows.Services.Store;
#endif

namespace VelaShell.Services.Update;

internal enum StoreUpdateResult { Available, Current, Limited, Busy, Completed, Canceled, Failed }
internal delegate Task<StoreUpdateResult> StoreOffer(nint owner);

/// <summary>只由关于页在 UI 线程调用。缓存商店返回的包,不缓存窗口句柄。</summary>
internal sealed class StoreUpdateService(string directory, Func<nint, Task<StoreOffer?>> query, TimeProvider clock)
{
    public static StoreUpdateService? Current { get; } =
#if WINDOWS
        AppPackaging.IsPackaged ? new(VelaShellStoragePaths.DefaultRootDirectory, QueryAsync, TimeProvider.System) : null;
#else
        null;
#endif

    private StoreOffer? _offer;
    private bool _busy;
    public bool HasOffer => _offer is not null;
    public DateTimeOffset NextCheck { get; private set; }

    public async Task<StoreUpdateResult> RunAsync(nint owner, bool install)
    {
        if (_busy)
        {
            return StoreUpdateResult.Busy;
        }
        if (owner == 0)
        {
            return StoreUpdateResult.Failed;
        }
        _busy = true;
        try
        {
            if (install)
            {
                if (_offer is null)
                {
                    return StoreUpdateResult.Failed;
                }
                StoreUpdateResult result = await _offer(owner);
                if (result == StoreUpdateResult.Completed)
                {
                    _offer = null;
                }
                return result;
            }
            if (!ReserveCheck())
            {
                return StoreUpdateResult.Limited;
            }
            _offer = await query(owner);
            return HasOffer ? StoreUpdateResult.Available : StoreUpdateResult.Current;
        }
        finally
        {
            _busy = false;
        }
    }

    // https://learn.microsoft.com/uwp/api/windows.services.store.storecontext.getappandoptionalstorepackageupdatesasync#detection-frequency
    // 同一用户的不同 --data-root 实例共享配额。先持久化再请求,异常退出也计数;写入失败不发请求。
    private bool ReserveCheck()
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "store-checks.json");
        using var lease = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        DateTimeOffset now = clock.GetUtcNow();
        List<DateTimeOffset> checks = File.Exists(path)
            ? JsonSerializer.Deserialize<List<DateTimeOffset>>(File.ReadAllText(path)) ?? throw new InvalidDataException()
            : [];
        checks.RemoveAll(time => time <= now.AddHours(-24));
        checks.Sort();
        NextCheck = checks.Count == 0 ? now : checks[^1].AddMinutes(30);
        if (checks.Count >= 10 && checks[^10].AddHours(24) > NextCheck)
        {
            NextCheck = checks[^10].AddHours(24);
        }
        if (now < NextCheck)
        {
            return false;
        }
        checks.Add(now);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(checks));
        File.Move(path + ".tmp", path, overwrite: true);
        return true;
    }

#if WINDOWS
    private static StoreContext ContextFor(nint owner)
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            throw new InvalidOperationException("StoreContext must be accessed on the UI thread.");
        }
        StoreContext context = StoreContext.GetDefault();
        WinRT.Interop.InitializeWithWindow.Initialize(context, owner);
        return context;
    }

    private static async Task<StoreOffer?> QueryAsync(nint owner)
    {
        var updates = await ContextFor(owner).GetAppAndOptionalStorePackageUpdatesAsync();
        if (updates.Count == 0)
        {
            return null;
        }
        return async window =>
        {
            var result = await ContextFor(window).RequestDownloadAndInstallStorePackageUpdatesAsync(updates);
            return result.OverallState switch
            {
                StorePackageUpdateState.Completed => StoreUpdateResult.Completed,
                StorePackageUpdateState.Canceled => StoreUpdateResult.Canceled,
                _ => StoreUpdateResult.Failed
            };
        };
    }
#endif
}

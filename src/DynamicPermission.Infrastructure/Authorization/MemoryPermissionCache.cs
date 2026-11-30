using System.Collections.Concurrent;
using DynamicPermission.Application.Common.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DynamicPermission.Infrastructure.Authorization;

/// <summary>
/// Cache permission hiệu lực trong bộ nhớ cho từng người dùng.
/// Generation được dùng để phát hiện dữ liệu cũ sau khi user, role hoặc toàn bộ cache bị thay đổi.
/// </summary>
public sealed class MemoryPermissionCache : IPermissionCache
{
    private const string CacheKeyPrefix = "dynamic-permission:v1:user";

    private readonly IMemoryCache _memoryCache;
    private readonly TimeSpan _expiration;

    // Mỗi user/role có một generation riêng để đánh dấu cache cũ khi dữ liệu liên quan thay đổi.
    private readonly ConcurrentDictionary<Guid, long> _userGenerations = new();
    private readonly ConcurrentDictionary<Guid, long> _roleGenerations = new();

    // Chỉ cho phép một request cùng lúc nạp cache cho cùng một user.
    private readonly KeyedAsyncLock<Guid> _userLocks = new();

    // Generation toàn cục tăng lên khi toàn bộ cache permission phải được làm mới.
    private long _globalGeneration;

    // Fencing token phát hiện role bị invalidate trong khi loader đang chạy.
    private long _roleInvalidationGeneration;

    /// <summary>
    /// Khởi tạo cache từ cấu hình, ví dụ PermissionCache:ExpirationSeconds.
    /// </summary>
    public MemoryPermissionCache(IMemoryCache memoryCache, IOptions<PermissionCacheOptions> options)
        : this(memoryCache, TimeSpan.FromSeconds(options.Value.ExpirationSeconds))
    {}

    /// <summary>
    /// Khởi tạo cache với thời gian hết hạn cụ thể.
    /// </summary>
    public MemoryPermissionCache(IMemoryCache memoryCache, TimeSpan expiration)
    {
        ArgumentNullException.ThrowIfNull(memoryCache);
        if (expiration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(expiration), "Cache expiration must be positive.");
        }

        _memoryCache = memoryCache;
        _expiration = expiration;
    }

    public async Task<IReadOnlySet<string>> GetOrCreateAsync(Guid userId, Func<CancellationToken, Task<PermissionCacheSnapshot>> loader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loader);

        // Kiểm tra nhanh trước lock để tránh chờ không cần thiết.
        if (TryGetCurrent(userId, out var cachedPermissions))
        {
            return cachedPermissions;
        }

        // Serialize cache miss theo user để tránh nhiều request cùng nạp permission một lúc.
        using (await _userLocks.AcquireAsync(userId, ct))
        {
            while (true)
            {
                // Double-check: request khác có thể đã nạp cache trong lúc chờ lock.
                if (TryGetCurrent(userId, out cachedPermissions))
                {
                    return cachedPermissions;
                }

                // Lưu generation tại thời điểm bắt đầu load để phát hiện dữ liệu thay đổi giữa chừng.
                var userGeneration = GetGeneration(_userGenerations, userId);
                var globalGeneration = Interlocked.Read(ref _globalGeneration);
                var roleInvalidationGeneration = Interlocked.Read(ref _roleInvalidationGeneration);

                // Loader lấy RoleId và permissions cùng lúc trong một truy vấn.
                var snapshot = await loader(ct);
                var roleId = snapshot.RoleId;

                // Chụp role generation sau khi biết role từ snapshot.
                var roleGeneration = roleId.HasValue
                    ? GetGeneration(_roleGenerations, roleId.Value)
                    : 0;

                // Retry nếu bất kỳ cache scope nào bị invalidated trong quá trình load.
                if (userGeneration != GetGeneration(_userGenerations, userId)
                    || globalGeneration != Interlocked.Read(ref _globalGeneration)
                    || roleInvalidationGeneration != Interlocked.Read(ref _roleInvalidationGeneration))
                {
                    continue;
                }

                // Loại permission trùng lặp và so khớp permission code không phân biệt hoa/thường.
                var immutableCodes = snapshot.PermissionCodes
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var entry = new CacheEntry(
                    userGeneration,
                    globalGeneration,
                    roleId,
                    roleGeneration,
                    immutableCodes);

                // Cache entry có generation trong key để dữ liệu cũ không thể được xem là dữ liệu hiện tại.
                _memoryCache.Set(
                    GetCacheKey(userId, userGeneration),
                    entry,
                    new MemoryCacheEntryOptions
                    {
                        AbsoluteExpirationRelativeToNow = _expiration
                    });

                if (IsCurrent(userId, entry))
                {
                    return CreatePermissionSet(entry.PermissionCodes);
                }
            }
        }
    }

    /// <summary>
    /// Invalidate cache của một user bằng cách tăng user generation.
    /// </summary>
    public void InvalidateUser(Guid userId)
    {
        _userGenerations.AddOrUpdate(userId, 1, static (_, generation) => checked(generation + 1));
    }

    /// <summary>
    /// Invalidate cache của tất cả user thuộc role bằng cách tăng role generation.
    /// </summary>
    public void InvalidateRole(Guid roleId)
    {
        Interlocked.Increment(ref _roleInvalidationGeneration);
        _roleGenerations.AddOrUpdate(roleId, 1, static (_, generation) => checked(generation + 1));
    }

    /// <summary>
    /// Invalidate toàn bộ permission cache bằng generation toàn cục.
    /// </summary>
    public void InvalidateAll()
    {
        Interlocked.Increment(ref _globalGeneration);
    }

    /// <summary>
    /// Lấy cache hiện hành cho user.
    /// </summary>
    private bool TryGetCurrent(Guid userId, out IReadOnlySet<string> permissions)
    {
        var userGeneration = GetGeneration(_userGenerations, userId);
        if (_memoryCache.TryGetValue(GetCacheKey(userId, userGeneration), out CacheEntry? entry)
            && entry is not null
            && IsCurrent(userId, entry))
        {
            // Tạo collection mới để caller không thể thay đổi mã permission được lưu trong cache.
            permissions = CreatePermissionSet(entry.PermissionCodes);
            return true;
        }

        // Cùng StringComparer với cache hit để so permission luôn case-insensitive.
        permissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return false;
    }

    /// <summary>
    /// Kiểm tra entry còn khớp user, global và role generation hiện tại hay không.
    /// </summary>
    private bool IsCurrent(Guid userId, CacheEntry entry)
    {
        if (entry.UserGeneration != GetGeneration(_userGenerations, userId)
            || entry.GlobalGeneration != Interlocked.Read(ref _globalGeneration))
        {
            return false;
        }

        return !entry.RoleId.HasValue
            || entry.RoleGeneration == GetGeneration(_roleGenerations, entry.RoleId.Value);
    }

    private static long GetGeneration(ConcurrentDictionary<Guid, long> generations, Guid id)
    {
        return generations.GetOrAdd(id, 0);
    }

    // Generation nằm trong key giúp bỏ qua entry cũ thay vì phụ thuộc việc xóa entry khỏi IMemoryCache.
    private static string GetCacheKey(Guid userId, long generation)
    {
        return $"{CacheKeyPrefix}:{userId}:generation:{generation}";
    }

    private static IReadOnlySet<string> CreatePermissionSet(IEnumerable<string> permissionCodes)
    {
        return new HashSet<string>(permissionCodes, StringComparer.OrdinalIgnoreCase);
    }

    // Snapshot cache bất biến; PermissionCodes không được thay đổi sau khi entry được tạo.
    private sealed record CacheEntry(
        long UserGeneration,
        long GlobalGeneration,
        Guid? RoleId,
        long RoleGeneration,
        string[] PermissionCodes);
}

public sealed class PermissionCacheOptions
{
    // Thời gian mặc định khi không cấu hình PermissionCache:ExpirationSeconds.
    public int ExpirationSeconds { get; set; } = 3600;
}

/// <summary>
/// Async keyed lock giúp các request của cùng một key không đồng thời nạp cache.
/// </summary>
internal sealed class KeyedAsyncLock<TKey> where TKey : notnull
{
    private readonly object _sync = new();
    private readonly Dictionary<TKey, Entry> _entries = new();

    public async ValueTask<IDisposable> AcquireAsync(TKey key, CancellationToken ct)
    {
        Entry entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries.Add(key, entry);
            }

            // ReferenceCount giữ entry tồn tại khi nhiều caller cùng chờ hoặc đang sử dụng semaphore.
            entry.ReferenceCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct);

            // Releaser tự giải semaphore và giảm reference count khi Dispose được gọi.
            return new Releaser(this, key, entry);
        }
        catch
        {
            // Caller bị hủy trước khi nhận lock vẫn phải giảm reference count.
            ReleaseReference(key, entry);
            throw;
        }
    }

    private void Release(TKey key, Entry entry)
    {
        entry.Semaphore.Release();
        ReleaseReference(key, entry);
    }

    private void ReleaseReference(TKey key, Entry entry)
    {
        lock (_sync)
        {
            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0)
            {
                // Không còn request nào dùng entry; xóa khỏi dictionary và giải semaphore.
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ReferenceCount { get; set; }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly KeyedAsyncLock<TKey> _owner;
        private readonly TKey _key;
        private readonly Entry _entry;
        private int _disposed;

        public Releaser(KeyedAsyncLock<TKey> owner, TKey key, Entry entry)
        {
            _owner = owner;
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.Release(_key, _entry);
            }
        }
    }
}

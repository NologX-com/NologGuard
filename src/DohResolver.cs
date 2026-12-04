using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace NologGuard
{
    public interface IDnsResolver
    {
        Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
    }

    /// <summary>
    /// Zero-dependency HTTP/2 DNS-over-HTTPS resolver built on Windows WinHTTP.
    /// Uses direct bootstrap IPs for built-in providers to eliminate plain-DNS leaks.
    /// </summary>
    public sealed class DohResolver : IDnsResolver, IDisposable
    {
        private static readonly IPAddress[] EmptyAddresses = new IPAddress[0];

        private readonly ConcurrentDictionary<string, CacheEntry> _cache =
            new ConcurrentDictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, Task<IPAddress[]>> _inflight =
            new ConcurrentDictionary<string, Task<IPAddress[]>>(StringComparer.OrdinalIgnoreCase);

        private sealed class CacheEntry
        {
            public IPAddress[] Addresses;
            public DateTime ExpiresUtc;
        }

        private readonly ConcurrentDictionary<string, IntPtr> _connCache =
            new ConcurrentDictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);

        private IntPtr _sessionHandle;
        private readonly object _providerLock = new object();
        private readonly object _connCreateLock = new object();
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private DohProvider _provider;
        private int _preferredTargetIndex = 0;
        private long _totalQueries;
        private long _cacheHits;
        private bool _disposed;

        public DohResolver(DohProvider provider)
        {
            _provider = provider ?? DohProvider.Presets[0];
            _sessionHandle = WinHttpHelper.CreateHttp2Session(AppConfig.UserAgent, 4000, 5000);
        }

        public long TotalQueries { get { return Interlocked.Read(ref _totalQueries); } }
        public long CacheHits { get { return Interlocked.Read(ref _cacheHits); } }

        public DohProvider CurrentProvider
        {
            get
            {
                lock (_providerLock) { return _provider; }
            }
        }

        public void SetProvider(DohProvider provider)
        {
            if (provider == null) return;
            lock (_providerLock)
            {
                if (!string.Equals(_provider.Url, provider.Url, StringComparison.OrdinalIgnoreCase))
                {
                    _provider = provider;
                    Interlocked.Exchange(ref _preferredTargetIndex, 0);
                    _cache.Clear();
                }
            }
        }

        public void ClearCache()
        {
            _cache.Clear();
        }

        public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            string normalized = DomainMatcher.NormalizeHost(host);
            if (string.IsNullOrEmpty(normalized))
            {
                return new IPAddress[0];
            }

            IPAddress literalIp;
            if (DomainMatcher.LooksLikeIpLiteral(normalized) && IPAddress.TryParse(normalized, out literalIp))
            {
                return new IPAddress[] { literalIp };
            }

            if (DomainMatcher.IsLocalOnlyHostname(normalized))
            {
                return await ResolveSystemFallbackAsync(normalized).ConfigureAwait(false);
            }

            Interlocked.Increment(ref _totalQueries);

            CacheEntry cached;
            if (_cache.TryGetValue(normalized, out cached) && cached.ExpiresUtc > DateTime.UtcNow)
            {
                Interlocked.Increment(ref _cacheHits);
                return cached.Addresses;
            }

            Task<IPAddress[]> inflightTask = _inflight.GetOrAdd(
                normalized,
                delegate(string key) { return ResolveAndCacheAsync(key, _disposeCts.Token); });

            return await inflightTask.ConfigureAwait(false);
        }

        public async Task<Tuple<bool, int, string>> ProbeLatencyAsync(CancellationToken ct)
        {
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                DohProvider provider = CurrentProvider;
                DnsWireCodec.DnsParseResult res = await QuerySingleTypeAsync(provider, "example.com", DnsWireCodec.TypeA, ct).ConfigureAwait(false);
                sw.Stop();
                if (res != null && res.Addresses.Count > 0)
                {
                    return Tuple.Create(true, (int)sw.ElapsedMilliseconds, res.Addresses[0].ToString());
                }
                return Tuple.Create(false, (int)sw.ElapsedMilliseconds, "No DNS answer");
            }
            catch (Exception ex)
            {
                sw.Stop();
                return Tuple.Create(false, (int)sw.ElapsedMilliseconds, ex.Message);
            }
        }

        private async Task<IPAddress[]> ResolveAndCacheAsync(string host, CancellationToken ct)
        {
            try
            {
                DohProvider provider = CurrentProvider;
                DnsWireCodec.DnsParseResult aRes = await QuerySingleTypeAsync(provider, host, DnsWireCodec.TypeA, ct).ConfigureAwait(false);

                List<IPAddress> list = new List<IPAddress>();
                int ttl = 60;
                bool cacheNegative = false;

                if (aRes != null && aRes.Addresses.Count > 0)
                {
                    List<IPAddress> safeA = FilterSafeDohAddresses(aRes.Addresses);
                    if (safeA.Count > 0)
                    {
                        list.AddRange(safeA);
                        ttl = aRes.MinTtlSeconds;
                    }
                    else
                    {
                        // DoH returned sinkhole / loopback-only A records (e.g. 0.0.0.0 or 127.0.0.1)
                        cacheNegative = true;
                        ttl = 20;
                    }
                }
                else if (aRes != null && aRes.RCode == 3)
                {
                    // NXDOMAIN: domain does not exist for any record type; skip redundant AAAA roundtrip.
                    cacheNegative = true;
                    ttl = 20;
                }
                else
                {
                    DnsWireCodec.DnsParseResult aaaaRes = await QuerySingleTypeAsync(provider, host, DnsWireCodec.TypeAAAA, ct).ConfigureAwait(false);
                    if (aaaaRes != null && aaaaRes.Addresses.Count > 0)
                    {
                        List<IPAddress> safeAAAA = FilterSafeDohAddresses(aaaaRes.Addresses);
                        if (safeAAAA.Count > 0)
                        {
                            list.AddRange(safeAAAA);
                            ttl = aaaaRes.MinTtlSeconds;
                        }
                        else
                        {
                            cacheNegative = true;
                            ttl = 20;
                        }
                    }
                    else if (aaaaRes != null && (aaaaRes.RCode == 0 || aaaaRes.RCode == 3))
                    {
                        cacheNegative = true;
                        ttl = 15;
                    }
                }

                if (list.Count == 0)
                {
                    if (cacheNegative)
                    {
                        if (_cache.Count > 4096) PruneExpiredCache();
                        _cache[host] = new CacheEntry
                        {
                            Addresses = EmptyAddresses,
                            ExpiresUtc = DateTime.UtcNow.AddSeconds(ttl)
                        };
                    }
                    return EmptyAddresses;
                }

                if (_cache.Count > 4096)
                {
                    PruneExpiredCache();
                }

                IPAddress[] result = list.ToArray();
                _cache[host] = new CacheEntry
                {
                    Addresses = result,
                    ExpiresUtc = DateTime.UtcNow.AddSeconds(ttl)
                };

                return result;
            }
            finally
            {
                Task<IPAddress[]> removed;
                _inflight.TryRemove(host, out removed);
            }
        }

        internal static List<IPAddress> FilterSafeDohAddresses(List<IPAddress> raw)
        {
            List<IPAddress> safe = new List<IPAddress>(raw != null ? raw.Count : 0);
            if (raw == null) return safe;

            for (int i = 0; i < raw.Count; i++)
            {
                IPAddress ip = raw[i];
                if (!IsSafeExternalDohAddress(ip)) continue;
                safe.Add(ip);
            }
            return safe;
        }

        private static bool IsSafeExternalDohAddress(IPAddress ip)
        {
            if (ip == null) return false;
            if (IPAddress.IsLoopback(ip)) return false;
            if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;

            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                byte[] b4 = ip.GetAddressBytes();
                if (b4[0] == 0) return false; // 0.0.0.0/8 ("this network" / sinkhole)
                return true;
            }

            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                byte[] b16 = ip.GetAddressBytes();
                bool isMapped = true;
                for (int i = 0; i < 10; i++)
                {
                    if (b16[i] != 0)
                    {
                        isMapped = false;
                        break;
                    }
                }
                if (isMapped && b16[10] == 0xFF && b16[11] == 0xFF)
                {
                    if (b16[12] == 0 || b16[12] == 127) return false;
                }
            }

            return true;
        }

        private void PruneExpiredCache()
        {
            DateTime now = DateTime.UtcNow;
            List<KeyValuePair<string, DateTime>> remaining = new List<KeyValuePair<string, DateTime>>();

            foreach (KeyValuePair<string, CacheEntry> kv in _cache)
            {
                if (kv.Value.ExpiresUtc <= now)
                {
                    CacheEntry ignored;
                    _cache.TryRemove(kv.Key, out ignored);
                }
                else
                {
                    remaining.Add(new KeyValuePair<string, DateTime>(kv.Key, kv.Value.ExpiresUtc));
                }
            }

            if (_cache.Count > 4096 && remaining.Count > 3072)
            {
                remaining.Sort(delegate(KeyValuePair<string, DateTime> a, KeyValuePair<string, DateTime> b)
                {
                    return DateTime.Compare(a.Value, b.Value);
                });

                int toEvict = remaining.Count - 3072;
                for (int i = 0; i < toEvict; i++)
                {
                    CacheEntry ignored;
                    _cache.TryRemove(remaining[i].Key, out ignored);
                }
            }
        }

        private IntPtr GetOrCreateConnection(string connectTarget, ushort port)
        {
            string key = connectTarget + ":" + port;
            IntPtr existing;
            if (_connCache.TryGetValue(key, out existing) && existing != IntPtr.Zero)
            {
                return existing;
            }

            lock (_connCreateLock)
            {
                if (_disposed || _sessionHandle == IntPtr.Zero)
                {
                    throw new ObjectDisposedException("DohResolver");
                }
                if (_connCache.TryGetValue(key, out existing) && existing != IntPtr.Zero)
                {
                    return existing;
                }
                IntPtr created = WinHttpHelper.CreateConnection(_sessionHandle, connectTarget, port);
                _connCache[key] = created;
                return created;
            }
        }

        private void EvictConnection(string connectTarget, ushort port, IntPtr failedHandle)
        {
            string key = connectTarget + ":" + port;
            lock (_connCreateLock)
            {
                IntPtr current;
                if (_connCache.TryGetValue(key, out current) && current == failedHandle)
                {
                    IntPtr removed;
                    _connCache.TryRemove(key, out removed);
                    WinHttpHelper.CloseHandle(removed);
                }
            }
        }

        private Task<DnsWireCodec.DnsParseResult> QuerySingleTypeAsync(
            DohProvider provider,
            string host,
            ushort qType,
            CancellationToken ct)
        {
            return Task.Run(delegate()
            {
                ct.ThrowIfCancellationRequested();
                byte[] query = DnsWireCodec.BuildQuery(host, qType);

                string[] targets = (provider.BootstrapIps != null && provider.BootstrapIps.Length > 0)
                    ? provider.BootstrapIps
                    : new string[] { provider.Host };

                string hostHeader = provider.Port == 443
                    ? provider.Host
                    : (provider.Host + ":" + provider.Port);
                string headers = "Host: " + hostHeader + "\r\n" +
                                 "Content-Type: application/dns-message\r\n" +
                                 "Accept: application/dns-message\r\n";

                int startIdx = Thread.VolatileRead(ref _preferredTargetIndex);
                if (startIdx < 0 || startIdx >= targets.Length) startIdx = 0;

                Exception lastEx = null;
                for (int offset = 0; offset < targets.Length; offset++)
                {
                    ct.ThrowIfCancellationRequested();
                    int idx = (startIdx + offset) % targets.Length;
                    string connectTarget = targets[idx];
                    if (connectTarget.IndexOf(':') >= 0 && !connectTarget.StartsWith("[", StringComparison.Ordinal))
                    {
                        connectTarget = "[" + connectTarget + "]";
                    }

                    IntPtr conn = IntPtr.Zero;
                    try
                    {
                        if (_disposed || _sessionHandle == IntPtr.Zero)
                        {
                            throw new ObjectDisposedException("DohResolver");
                        }

                        conn = GetOrCreateConnection(connectTarget, provider.Port);
                        int status;
                        byte[] rawResp = WinHttpHelper.ExecuteRequestOnConnection(
                            conn,
                            "POST",
                            provider.Path,
                            headers,
                            query,
                            65536,
                            false,
                            out status);

                        if (status != 200)
                        {
                            throw new IOException("DoH HTTP status " + status);
                        }

                        DnsWireCodec.DnsParseResult parsed = DnsWireCodec.ParseResponse(rawResp, qType);
                        if (parsed.RCode == 0 || parsed.RCode == 3)
                        {
                            Interlocked.Exchange(ref _preferredTargetIndex, idx);
                            return parsed;
                        }
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                        if (conn != IntPtr.Zero)
                        {
                            EvictConnection(connectTarget, provider.Port, conn);
                        }
                    }
                }

                if (lastEx != null)
                {
                    throw lastEx;
                }

                return new DnsWireCodec.DnsParseResult
                {
                    RCode = -1,
                    Addresses = new List<IPAddress>(),
                    MinTtlSeconds = 60
                };
            }, ct);
        }

        private static async Task<IPAddress[]> ResolveSystemFallbackAsync(string host)
        {
            try
            {
                IPAddress[] addrs = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                return addrs ?? new IPAddress[0];
            }
            catch
            {
                return new IPAddress[0];
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _disposeCts.Cancel(); } catch { }

            lock (_connCreateLock)
            {
                foreach (KeyValuePair<string, IntPtr> kv in _connCache)
                {
                    WinHttpHelper.CloseHandle(kv.Value);
                }
                _connCache.Clear();

                WinHttpHelper.CloseHandle(_sessionHandle);
                _sessionHandle = IntPtr.Zero;
            }

            try { _disposeCts.Dispose(); } catch { }
        }
    }
}

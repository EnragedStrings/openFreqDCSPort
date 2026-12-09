using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using OpenFreq.Common.Satcom;
using SGPdotNET.Propagation;
using SGPdotNET.TLE;

[assembly: InternalsVisibleTo("OpenFreq.Server.Tests")]

namespace OpenFreqServer.Satcom;

/// <summary>
/// Resolves each catalog satellite's current position, once per <see cref="SatcomServerConfig.PropagationHz"/>
/// tick, on a background timer (never on any request/audio path). Two first-class modes:
///
/// - StaticGeo: fixed longitude/altitude, no time dependence, no network.
/// - LiveTle: real orbital position. Elements are fetched from CelesTrak by
///   <see cref="CachingRemoteTleProvider"/> (a vetted part of the SGP.NET library, not hand-rolled --
///   it owns the HTTPS fetch, on-disk caching, and max-age refresh logic) and propagated with
///   SGP.NET's <see cref="Sgp4"/> (a vetted SGP4 implementation, not a hand-rolled propagator).
///   SGP.NET's own EciCoordinate.ToGeodetic() performs the TEME-&gt;geodetic conversion (nutation/
///   sidereal-time-aware), which is preferred here over this project's own SatcomOrbitMath for the
///   live path -- SatcomOrbitMath remains available (and tested) as a simpler, documented utility,
///   not the primary conversion for real ephemeris.
///
/// Never crashes or hard-fails without internet: a fetch/propagation failure marks the satellite's
/// last-known position stale and, once no cached position exists at all, falls back to the
/// satellite definition's own Static* fields. All work here (HTTP, SGP4, JSON/TLE parsing) is
/// strictly background-timer-only; consumers read a small precomputed position snapshot from a
/// lock-free ConcurrentDictionary.
/// </summary>
public sealed class SatcomEphemerisService : IDisposable
{
    private readonly IReadOnlyList<SatcomSatelliteDefinition> _catalog;
    private readonly SatcomServerConfig _config;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, SatcomSatellitePosition> _positions = new();
    private readonly Dictionary<string, CachingRemoteTleProvider> _tleProviders = new();
    private readonly Dictionary<string, DateTime> _lastGoodPropagationUtc = new();
    private readonly Dictionary<string, Tle> _lastTle = new();  // newest elements per satellite (fetched or disk cache)
    private readonly HashSet<string> _staticFallbackLogged = new();
    private Timer? _timer;
    private int _passRunning;

    /// <summary>CachingRemoteTleProvider.GetTle re-attempts a live network fetch on every call
    /// once its own on-disk-cache-freshness window (MaxAge) has passed, and never advances its
    /// internal LastRefresh on failure, and a fetch blocks for the whole connect timeout (~21 s
    /// when CelesTrak is unreachable). Server 2026-11-14/15: with the timer firing every second
    /// and passes overlapping, each of 11 satellites was fetched and logged (with a stack trace)
    /// about once a second for 21 h -- 99.6% of a 1 GB log, and ~100 thread-pool threads blocked
    /// at any time. Now: one pass at a time (_passRunning), and one network-wide backoff after a
    /// failed fetch (the network is shared, so all satellites wait) that doubles per failure from
    /// FailedFetchRetryBackoff up to MaxFetchRetryBackoff. Positions keep moving meanwhile, from
    /// the last elements (_lastTle).</summary>
    private static readonly TimeSpan FailedFetchRetryBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxFetchRetryBackoff = TimeSpan.FromMinutes(30);
    private DateTime _fetchBackoffUntilUtc = DateTime.MinValue;
    private int _fetchFailureStreak;

    /// <summary>Tests only: replaces the CelesTrak fetch (satellite id, NORAD id -> elements; throw to fail).</summary>
    internal Func<string, int, Tle>? FetchOverride { get; set; }

    public SatcomEphemerisService(IReadOnlyList<SatcomSatelliteDefinition> catalog, SatcomServerConfig config,
        ILogger logger)
    {
        _catalog = catalog;
        _config = config;
        _logger = logger;

        Directory.CreateDirectory(ResolveCacheDirectory());

        foreach (var sat in _catalog)
        {
            if (sat.EphemerisMode != SatcomEphemerisMode.LiveTle || sat.NoradId is not { } noradId)
                continue;

            try
            {
                // CATNR/FORMAT=TLE is CelesTrak's stable per-satellite element endpoint; three-line
                // format includes the object name line SGP.NET's Tle type expects.
                var uri = new Uri($"https://celestrak.org/NORAD/elements/gp.php?CATNR={noradId}&FORMAT=TLE");
                var cacheFile = Path.Combine(ResolveCacheDirectory(), $"sat_{noradId}.tle");
                _tleProviders[sat.Id] = new CachingRemoteTleProvider(
                    threeLine: true,
                    maxAge: TimeSpan.FromHours(Math.Max(0.1, _config.EphemerisFetchIntervalHours)),
                    localFilename: cacheFile,
                    sources: [uri]);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SATCOM: failed to set up LiveTle provider for {SatelliteId} (NORAD {NoradId})",
                    sat.Id, noradId);
            }
        }
    }

    private string ResolveCacheDirectory() =>
        Path.IsPathRooted(_config.EphemerisCacheDirectory)
            ? _config.EphemerisCacheDirectory
            : Path.Combine(AppContext.BaseDirectory, _config.EphemerisCacheDirectory);

    public void Start()
    {
        var periodMs = (int)Math.Max(50.0, 1000.0 / Math.Max(0.1, _config.PropagationHz));
        _timer = new Timer(_ => SafePropagateAll(), null, dueTime: 0, period: periodMs);
    }

    private void SafePropagateAll()
    {
        // A pass can block for minutes on an unreachable CelesTrak; the timer must not start more on top of it.
        if (Interlocked.Exchange(ref _passRunning, 1) == 1) return;
        try { PropagateAll(); }
        catch (Exception ex) { _logger.LogError(ex, "SATCOM: unhandled error during ephemeris propagation tick"); }
        finally { Volatile.Write(ref _passRunning, 0); }
    }

    /// <summary>Runs one propagation pass synchronously -- public so tests can drive deterministic
    /// StaticGeo/LiveTle-with-injected-cache scenarios without waiting on the background timer.</summary>
    public void PropagateAll()
    {
        var nowUtc = DateTime.UtcNow;
        var nowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        foreach (var sat in _catalog)
        {
            if (!sat.Enabled) continue;

            if (sat.EphemerisMode == SatcomEphemerisMode.StaticGeo)
            {
                _positions[sat.Id] = new SatcomSatellitePosition(
                    sat.Id, 0.0, sat.StaticLongitudeDeg, sat.StaticAltitudeMeters, nowUnixMs, IsStale: false);
                continue;
            }

            PropagateLiveTle(sat, nowUtc, nowUnixMs);
        }
    }

    private void PropagateLiveTle(SatcomSatelliteDefinition sat, DateTime nowUtc, long nowUnixMs)
    {
        if (sat.NoradId is not { } noradId || !_tleProviders.TryGetValue(sat.Id, out var provider))
        {
            FallBackToStatic(sat, nowUnixMs, "no NORAD id / provider configured");
            return;
        }

        if (nowUtc < _fetchBackoffUntilUtc)
        {
            // Backing off after a failed fetch: no network, but the satellite still moves, from the elements we
            // have (an earlier fetch, else the on-disk cache), marked stale.
            if (_lastTle.TryGetValue(sat.Id, out var known)) SetFromTle(sat, known, nowUtc, nowUnixMs, stale: true);
            else if (!_positions.ContainsKey(sat.Id) && !TryPropagateFromDiskCache(sat, noradId, nowUtc, nowUnixMs))
                FallBackToStatic(sat, nowUnixMs, "CelesTrak unreachable and no cached elements");
            return;
        }

        Tle fetched;
        try
        {
            fetched = FetchOverride != null ? FetchOverride(sat.Id, noradId) : provider.GetTle(noradId);
        }
        catch (Exception ex)
        {
            NoteFetchFailure(ex, nowUtc);
            if (_lastTle.TryGetValue(sat.Id, out var known)) SetFromTle(sat, known, nowUtc, nowUnixMs, stale: true);
            else if (!TryPropagateFromDiskCache(sat, noradId, nowUtc, nowUnixMs))
                FallBackToStatic(sat, nowUnixMs, $"no usable cached elements ({ex.GetBaseException().Message})");
            return;
        }

        if (_fetchFailureStreak > 0)
        {
            _logger.LogInformation("SATCOM: CelesTrak reachable again after {Failures} failed fetch(es)", _fetchFailureStreak);
            _fetchFailureStreak = 0;
        }

        try
        {
            _lastTle[sat.Id] = fetched;
            SetFromTle(sat, fetched, nowUtc, nowUnixMs, stale: false);
            _lastGoodPropagationUtc[sat.Id] = nowUtc;
        }
        catch (Exception ex)
        {
            var lastGood = _lastGoodPropagationUtc.GetValueOrDefault(sat.Id, DateTime.MinValue);
            var staleFor = nowUtc - lastGood;

            if (_positions.TryGetValue(sat.Id, out var lastPosition) && staleFor < TimeSpan.FromHours(24))
            {
                // Keep the last known good position (marked stale) rather than snapping to a
                // fallback -- a satellite that failed to propagate shouldn't visibly teleport.
                _positions[sat.Id] = lastPosition with { IsStale = true };
                _logger.LogDebug(ex, "SATCOM: propagation failed for {SatelliteId}, using last-known position (stale {StaleFor})",
                    sat.Id, staleFor);
            }
            else if (TryPropagateFromDiskCache(sat, noradId, nowUtc, nowUnixMs))
            {
                // No in-memory position yet (e.g. server just (re)started) and the network fetch
                // failed -- CachingRemoteTleProvider only reads its own on-disk cache file when
                // it's within EphemerisFetchIntervalHours (see SGP.NET's
                // CachingRemoteTleProvider.FetchNewTles); once that window passes it always
                // attempts a live fetch and throws on failure with no disk fallback of its own,
                // even though the cached elements (whatever their age) are almost always a far
                // better estimate than the satellite definition's placeholder Static* fields. So
                // we read the same file ourselves here, independent of that freshness window.
                _logger.LogDebug(ex, "SATCOM: propagation failed for {SatelliteId} with no in-memory position yet; " +
                    "using the on-disk TLE cache instead of a static fallback", sat.Id);
            }
            else
            {
                FallBackToStatic(sat, nowUnixMs, $"propagation failed and no usable cached position ({ex.Message})");
            }
        }
    }

    /// <summary>A CelesTrak fetch failed: back off all fetches (doubling per failure, capped) and say so once per
    /// outage, without the stack trace; later failures of the same outage go to Debug.</summary>
    private void NoteFetchFailure(Exception ex, DateTime nowUtc)
    {
        _fetchFailureStreak++;
        var backoff = TimeSpan.FromTicks(Math.Min(MaxFetchRetryBackoff.Ticks,
            FailedFetchRetryBackoff.Ticks << Math.Min(_fetchFailureStreak - 1, 16)));
        _fetchBackoffUntilUtc = nowUtc + backoff;
        if (_fetchFailureStreak == 1)
            _logger.LogWarning("SATCOM: CelesTrak fetch failed ({Reason}); satellites move on cached elements, " +
                               "retrying with backoff up to {MaxMinutes} min", ex.GetBaseException().Message,
                MaxFetchRetryBackoff.TotalMinutes);
        else
            _logger.LogDebug("SATCOM: CelesTrak fetch failed again ({Failures} in a row, next try in {Backoff})",
                _fetchFailureStreak, backoff);
    }

    private void SetFromTle(SatcomSatelliteDefinition sat, Tle tle, DateTime nowUtc, long nowUnixMs, bool stale)
    {
        var geo = new Sgp4(tle).FindPosition(nowUtc).ToGeodetic();
        _positions[sat.Id] = new SatcomSatellitePosition(
            sat.Id, geo.Latitude.Degrees, geo.Longitude.Degrees, geo.Altitude * 1000.0, nowUnixMs, IsStale: stale);
    }

    /// <summary>Reads and propagates from CachingRemoteTleProvider's own on-disk cache file
    /// directly, bypassing its MaxAge freshness check -- see the doc comment at its call site in
    /// PropagateLiveTle. Returns false (does not touch _positions) if the file is missing,
    /// unparseable, or doesn't contain this satellite's NORAD id.</summary>
    internal bool TryPropagateFromDiskCache(SatcomSatelliteDefinition sat, int noradId, DateTime nowUtc, long nowUnixMs)
    {
        var cacheFile = Path.Combine(ResolveCacheDirectory(), $"sat_{noradId}.tle");
        if (!File.Exists(cacheFile)) return false;

        try
        {
            // Line 0 is CachingRemoteTleProvider's own fetch timestamp (see its
            // WriteOutNewTles) -- skip it and parse the remaining 3-line-per-satellite TLE block
            // the same way its base RemoteTleProvider.PopulateTleTable does.
            var lines = File.ReadAllLines(cacheFile).Skip(1).ToArray();
            var tle = Tle.ParseElements(lines, threeLine: true)
                .FirstOrDefault(t => (int)t.NoradNumber == noradId);
            if (tle == null) return false;

            SetFromTle(sat, tle, nowUtc, nowUnixMs, stale: true);
            _lastTle[sat.Id] = tle;  // later ticks of an outage propagate from it without reading the file again
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SATCOM: failed to parse on-disk TLE cache for {SatelliteId}", sat.Id);
            return false;
        }
    }

    private void FallBackToStatic(SatcomSatelliteDefinition sat, long nowUnixMs, string reason)
    {
        // once per satellite: this runs every tick for as long as the cause lasts
        if (_staticFallbackLogged.Add(sat.Id))
            _logger.LogWarning("SATCOM: {SatelliteId} falling back to static position ({Reason})", sat.Id, reason);
        _positions[sat.Id] = new SatcomSatellitePosition(
            sat.Id, 0.0, sat.StaticLongitudeDeg, sat.StaticAltitudeMeters, nowUnixMs, IsStale: true);
    }

    public SatcomSatellitePosition? GetPosition(string satelliteId) =>
        _positions.TryGetValue(satelliteId, out var p) ? p : null;

    public IReadOnlyCollection<SatcomSatellitePosition> GetAllPositions() => _positions.Values.ToArray();

    public void Dispose() => _timer?.Dispose();
}

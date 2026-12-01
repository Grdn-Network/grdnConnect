// StatsTracker.cs
// Samples every locomotive's speed and pushes the distance each train has
// covered to the bot's /stats-push.
//
// The distance is the locomotive's own, in kilometres, and is not weighted by
// consist size. The JSON field is named carMiles because that is the wire
// format the bot reads.
//
// Host only: a client cannot see the whole world, so it has nothing to report.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Networking;

public class StatsTracker : MonoBehaviour
{
    // ── Timing ────────────────────────────────────────────────────────────────
    // Distance is an integral of speed over time, so a coarse sample interval
    // barely changes the total.
    private const float POLL_SEC  = 15f;   // speed-sample interval
    private const float FLUSH_SEC = 60f;   // push-to-bot interval

    private const float M_PER_KM  = 1000f;

    // Filters physics drift while the loco is standing still.
    private const float MIN_SPEED_MS = 0.5f;   // ~1.8 km/h

    // ── State ─────────────────────────────────────────────────────────────────
    // Keyed by train number, holding kilometres since the last flush.
    private readonly Dictionary<string, float> _accumulated = new Dictionary<string, float>();

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    private void Start()
    {
        StartCoroutine(PollLoop());
        StartCoroutine(FlushLoop());
    }

    // ── POLL: every loco's speed, once per POLL_SEC. ──────────────────────

    private IEnumerator PollLoop()
    {
        while (true)
        {
            yield return new WaitForSeconds(POLL_SEC);

            // Only the host sees every loco.
            if (!GRDNConnectBehaviour.IsHostOrSingleplayer()) continue;

            foreach (var loco in GRDNConnectBehaviour.AllLocos())
            {
                string train = ExtractNumber(loco.ID);
                if (string.IsNullOrEmpty(train)) continue;

                float speedMs = Mathf.Abs(loco.GetForwardSpeed()); // m/s

                // Ignore physics drift when the loco is effectively stationary
                if (speedMs < MIN_SPEED_MS) continue;

                // Kilometres covered this sample, by the loco itself.
                float delta = speedMs * POLL_SEC / M_PER_KM;

                if (!_accumulated.TryGetValue(train, out float prev)) prev = 0f;
                _accumulated[train] = prev + delta;
            }
        }
    }

    // ── FLUSH: push the accumulated totals, once per FLUSH_SEC. ───────────

    private IEnumerator FlushLoop()
    {
        while (true)
        {
            yield return new WaitForSeconds(FLUSH_SEC);

            if (!GRDNConnectBehaviour.IsHostOrSingleplayer()) continue;

            string pushUrl = GRDNConnectBehaviour.ActiveBotUrl?.TrimEnd('/');
            if (string.IsNullOrEmpty(pushUrl)) continue;
            if (_accumulated.Count == 0) continue;

            // Snapshot and clear atomically so the poll loop accumulates fresh data
            // while the HTTP request is in flight.
            var snapshot = new Dictionary<string, float>(_accumulated);
            _accumulated.Clear();

            StartCoroutine(PushStats(pushUrl, snapshot));
        }
    }

    // ── HTTP push ─────────────────────────────────────────────────────────

    private IEnumerator PushStats(string pushUrl, Dictionary<string, float> entries)
    {
        string secret = GRDNConnectBehaviour.ActiveBotSecret ?? "";
        string url    = pushUrl + "/stats-push";

        // Hand-built JSON: no serializer is referenced.
        var sb = new StringBuilder();
        sb.Append("{\"entries\":[");
        bool first = true;
        foreach (var kv in entries)
        {
            if (!first) sb.Append(",");
            first = false;
            string km = kv.Value.ToString("F4", CultureInfo.InvariantCulture);
            sb.Append($"{{\"trainNumber\":\"{Esc(kv.Key)}\",\"carMiles\":{km}}}");
        }
        sb.Append("]}");

        byte[] raw = Encoding.UTF8.GetBytes(sb.ToString());

        using (var req = new UnityWebRequest(url, "POST"))
        {
            req.uploadHandler   = new UploadHandlerRaw(raw);
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            if (!string.IsNullOrEmpty(secret))
                req.SetRequestHeader("x-secret", secret);

            yield return req.SendWebRequest();

            if (req.error != null)
                Main.ModEntry.Logger.Warning($"[StatsTracker] Push failed: {req.error}");
            else
                Main.LogVerbose($"[StatsTracker] Pushed distance for {entries.Count} train(s)");
        }
    }

    // ── Utility ───────────────────────────────────────────────────────────

    private static string ExtractNumber(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        var m = Regex.Match(id, @"(\d+)$");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string Esc(string s) =>
        s?.Replace("\\", "\\\\").Replace("\"", "\\\"") ?? "";
}

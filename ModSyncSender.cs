// ModSyncSender.cs
// BETA. Scans the host's installed UMM mods, classifies each with DVMP's
// ModCompatibilityManager, and POSTs the list to the bot's /mod-sync. Host only,
// from the UMM settings button or a session-config push carrying modSync. The
// bot gates the endpoint behind MOD_SYNC_BETA, so it is a no-op there until that
// is enabled.
//
// DVMP MultiplayerCompatibility to bot section:
//   All / Undefined / (no info) -> required
//   Client                      -> optional
//   Host                        -> host
//   Incompatible                -> skipped

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using UnityModManagerNet;

public class ModSyncSender : MonoBehaviour
{
    internal static ModSyncSender Instance;

    // UnityWebRequest waits indefinitely by default, so a stalled connection would
    // keep this coroutine alive for the session.
    private const int RequestTimeoutSeconds = 15;

    // ReadReleases runs on the main thread, so a large body would cost a frame.
    // Real manifests are about 1 KB.
    private const int MaxManifestBytes = 64 * 1024;

    // How long the scan waits for the pool threads. A real parse is a fraction of
    // a millisecond, so this only ever fires if a worker died.
    private const float ParseWaitSeconds = 5f;

    private void Awake() => Instance = this;

    // ── Reflection cache for Multiplayer.API.ModCompatibilityManager ────────────
    private static bool _resolved;
    private static Type _mgrType;
    private static PropertyInfo _instanceProp;
    private static MethodInfo _tryGetCompat;

    private static void Resolve()
    {
        if (_resolved) return;
        _resolved = true;
        try
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!asm.GetName().Name.StartsWith("Multiplayer", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (Type t in asm.GetExportedTypes())
                    if (t.Name == "ModCompatibilityManager") { _mgrType = t; break; }
                if (_mgrType != null) break;
            }
            if (_mgrType == null) return; // DVMP not loaded / not found

            // Instance is declared on DV.Utils.SingletonBehaviour<T>. GetProperty skips a
            // base type's static members without FlattenHierarchy, and without it this is
            // null and every mod falls back to required.
            _instanceProp = _mgrType.GetProperty("Instance",
                BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            _tryGetCompat = _mgrType.GetMethod("TryGetCompatibility",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }
        catch (Exception e)
        {
            Main.ModEntry.Logger.Warning($"[ModSync] Resolve failed: {e.Message}");
        }
    }

    // Returns "required", "optional" or "host", or null to skip an Incompatible
    // mod. Falls back to "required" when classification is unavailable, which is
    // DVMP's own safe default.
    private static string CategoryFor(string modId)
    {
        try
        {
            Resolve();
            if (_mgrType == null)
            {
                WarnClassifierUnavailable("the ModCompatibilityManager type was not found");
                return "required";
            }
            if (_instanceProp == null)
            {
                WarnClassifierUnavailable("its Instance property was not found");
                return "required";
            }
            if (_tryGetCompat == null)
            {
                WarnClassifierUnavailable("its TryGetCompatibility method was not found");
                return "required";
            }

            object mgr = _instanceProp.GetValue(null);
            if (mgr == null)
            {
                WarnClassifierUnavailable("ModCompatibilityManager.Instance is null");
                return "required";
            }

            object[] args = { modId, null };
            bool ok = (bool)_tryGetCompat.Invoke(mgr, args);
            if (!ok || args[1] == null) return "required"; // unknown mod, not a failure

            switch (args[1].ToString())
            {
                case "Host":         return "host";
                case "Client":       return "optional";
                case "Incompatible": return null;
                default:             return "required"; // All / Undefined / anything new
            }
        }
        catch (Exception e)
        {
            // Invoke wraps whatever the target threw in a
            // TargetInvocationException, whose own message names nothing.
            WarnClassifierUnavailable("it threw: " + (e.InnerException ?? e).Message);
            return "required";
        }
    }

    // Cleared at the start of every scan, so an unavailable classifier is
    // reported once per scan rather than once per mod.
    private static bool _loggedClassifierFailure;

    // An all-required scan looks like a success from Discord, so the reason has
    // to reach the host log.
    private static void WarnClassifierUnavailable(string step)
    {
        if (_loggedClassifierFailure) return;
        _loggedClassifierFailure = true;

        Main.ModEntry.Logger.Warning(
            $"[ModSync] Cannot classify mods ({step}). Every mod is being reported "
            + "as required, so the preset will have no host or optional section.");
    }

    // ── Trigger (from the UMM settings button) ──────────────────────────────────
    public void Trigger()
    {
        if (!GRDNConnectBehaviour.IsHostOrSingleplayer())
        {
            Main.ModEntry.Logger.Log("[ModSync] Not the host - nothing to sync.");
            return;
        }
        string botUrl = GRDNConnectBehaviour.ActiveBotUrl?.TrimEnd('/');
        if (string.IsNullOrEmpty(botUrl))
        {
            Main.ModEntry.Logger.Warning("[ModSync] No bot URL configured.");
            return;
        }
        StartCoroutine(SendScan(botUrl, false));
    }

    // ── Trigger (from a session-config push carrying modSync) ───────────────────
    internal void TriggerFromBot()
    {
        if (!GRDNConnectBehaviour.IsHostOrSingleplayer()) return;

        string botUrl = GRDNConnectBehaviour.ActiveBotUrl?.TrimEnd('/');
        if (string.IsNullOrEmpty(botUrl)) return;

        StartCoroutine(SendScan(botUrl, true));
    }

    // The list the bot last accepted. The bot pushes on a timer, so a host whose
    // mods have not changed must cost no manifest fetches and no log lines.
    private static string _lastAcceptedScan;

    // id, version and category are all the bot stores, so nothing else makes a
    // scan worth resending.
    private static string Fingerprint(
        List<UnityModManager.ModEntry> included,
        Dictionary<string, string> category)
    {
        var rows = new List<string>(included.Count);
        foreach (var entry in included)
            rows.Add(entry.Info.Id + "\u0000" + (entry.Info.Version ?? "")
                     + "\u0000" + category[entry.Info.Id]);

        rows.Sort(StringComparer.Ordinal);
        return string.Join("\u0001", rows.ToArray());
    }

    private IEnumerator SendScan(string botUrl, bool skipUnchanged)
    {
        string secret = GRDNConnectBehaviour.ActiveBotSecret ?? "";
        string url    = botUrl + "/mod-sync";

        var included = new List<UnityModManager.ModEntry>();
        var category = new Dictionary<string, string>();
        ClassifyMods(included, category);

        string stamp = Fingerprint(included, category);
        if (skipUnchanged && stamp == _lastAcceptedScan)
        {
            Main.LogVerbose("[ModSync] Mod list unchanged since the bot's last scan.");
            yield break;
        }

        // Links are resolved before the body is built, because a mod whose
        // HomePage gives nothing usable needs its manifest fetched first.
        var links = new Dictionary<string, string>();
        yield return ResolveLinks(included, links);

        string json = BuildScanJson(included, category, links, out int count);

        Main.ModEntry.Logger.Log($"[ModSync] Sending scan of {count} mod(s) to {url}");
        byte[] raw = Encoding.UTF8.GetBytes(json);

        using (var req = new UnityWebRequest(url, "POST"))
        {
            req.uploadHandler   = new UploadHandlerRaw(raw);
            req.downloadHandler = new DownloadHandlerBuffer();
            req.timeout         = RequestTimeoutSeconds;
            req.SetRequestHeader("Content-Type", "application/json");
            if (!string.IsNullOrEmpty(secret))
                req.SetRequestHeader("x-secret", secret);

            yield return req.SendWebRequest();

            if (req.error != null)
            {
                Main.ModEntry.Logger.Warning($"[ModSync] Push failed: {req.error}");
            }
            else
            {
                // The bot answers 503 while MOD_SYNC_BETA is off, so a gated push must
                // not suppress the next scan.
                if (req.responseCode >= 200 && req.responseCode < 300)
                    _lastAcceptedScan = stamp;

                Main.ModEntry.Logger.Log($"[ModSync] Bot replied: {req.downloadHandler.text}");
            }
        }
    }

    // ── Classify every enabled mod ──────────────────────────────────
    // Classification runs over the whole scan before anything is emitted, because
    // a mod's category can still change once every other mod's requirements are
    // known.
    private static void ClassifyMods(
        List<UnityModManager.ModEntry> included,
        Dictionary<string, string> category)
    {
        _loggedClassifierFailure = false;

        foreach (var entry in UnityModManager.modEntries)
        {
            if (entry == null || !entry.Enabled || entry.Info == null) continue;

            string id = entry.Info.Id;
            if (string.IsNullOrEmpty(id) || category.ContainsKey(id)) continue;

            string cat = CategoryFor(id);
            if (cat == null) continue; // Incompatible with multiplayer

            category[id] = cat;
            included.Add(entry);
        }

        PromoteRequirements(included, category);
    }

    // ── Build { "mods": [ { id, name, version, url, category }, ... ] } ──────────
    private static string BuildScanJson(
        List<UnityModManager.ModEntry> included,
        Dictionary<string, string> category,
        Dictionary<string, string> links,
        out int count)
    {

        count = 0;
        var sb = new StringBuilder();
        sb.Append("{\"mods\":[");
        bool first = true;

        foreach (var entry in included)
        {
            string id      = entry.Info.Id;
            string name    = string.IsNullOrEmpty(entry.Info.DisplayName) ? id : entry.Info.DisplayName;
            string version = entry.Info.Version ?? "";
            string url     = links.TryGetValue(id, out string link) ? link : "";

            if (!first) sb.Append(",");
            first = false;
            sb.Append("{");
            sb.Append($"\"id\":\"{Esc(id)}\",");
            sb.Append($"\"name\":\"{Esc(name)}\",");
            sb.Append($"\"version\":\"{Esc(version)}\",");
            sb.Append($"\"url\":\"{Esc(url)}\",");
            sb.Append($"\"category\":\"{category[id]}\"");
            sb.Append("}");
            count++;
        }

        sb.Append("]}");
        return sb.ToString();
    }

    // A mod that a required mod depends on is itself required, whatever DVMP calls
    // it: UMM will not load a mod whose requirement is missing, so a player who
    // skips the dependency loses the mod that needed it and dv-mp then refuses the
    // join. The live case is CommsRadioAPI, which dv-mp hardcodes as Client while
    // GRDNConnect lists it under Requirements.
    //
    // Repeats to a fixpoint because requirements chain. Promotion is one way, so
    // the loop ends after at most one pass per mod.
    private static void PromoteRequirements(
        List<UnityModManager.ModEntry> included,
        Dictionary<string, string> category)
    {
        var promoted = new List<string>();
        bool changed = true;

        while (changed)
        {
            changed = false;

            foreach (var entry in included)
            {
                if (category[entry.Info.Id] != "required") continue;

                // UMM has already parsed "Id-1.2.3" into key and version here, so
                // these keys are plain ids and need no stripping here.
                foreach (string needed in entry.Requirements.Keys)
                {
                    string current;
                    if (!category.TryGetValue(needed, out current) || current == "required")
                        continue;

                    category[needed] = "required";
                    promoted.Add(needed);
                    changed = true;
                }
            }
        }

        if (promoted.Count > 0)
            Main.ModEntry.Logger.Log(
                "[ModSync] Promoted to required as a dependency: "
                + string.Join(", ", promoted.ToArray()));
    }

    // One mod's link lookup. Fields are written by the pool thread and read by
    // the coroutine, so Parsed is volatile and is always written last.
    private class LinkJob
    {
        public string Id;
        public string Version;
        public string HomePage;

        public UnityWebRequest Request;
        public UnityWebRequestAsyncOperation Operation;

        public byte[] Body;
        public string Download;
        public string Reason = "it has no https Repository and no usable HomePage";
        public volatile bool Parsed;
    }

    // A mod's manifest beats its HomePage, because the manifest names the zip for
    // the exact installed version and a project page pins none. The preset is
    // matched on version, so a page link can send a player to the wrong build.
    //
    // A manifest may be hosted anywhere, so nothing in it is trusted except a
    // DownloadUrl that still passes TrustedUrl. The host fetches these, never the
    // bot, so the bot follows no URL a host supplied.
    private IEnumerator ResolveLinks(
        List<UnityModManager.ModEntry> included,
        Dictionary<string, string> links)
    {
        var jobs = new List<LinkJob>(included.Count);

        // Every request is started before any of them is waited on, so the fetches
        // overlap instead of running end to end.
        foreach (var entry in included)
        {
            var job = new LinkJob
            {
                Id       = entry.Info.Id,
                Version  = entry.Info.Version ?? "",
                HomePage = entry.Info.HomePage,
            };
            jobs.Add(job);

            string manifest = entry.Info.Repository;
            if (string.IsNullOrEmpty(manifest)
                || !manifest.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                continue;

            job.Request         = UnityWebRequest.Get(manifest);
            job.Request.timeout = RequestTimeoutSeconds;
            job.Operation       = job.Request.SendWebRequest();
        }

        yield return WaitForRequests(jobs);

        // The body is copied here because UnityWebRequest may only be touched on
        // the main thread. Decoding and parsing it happen on a pool thread.
        bool anyQueued = false;
        foreach (LinkJob job in jobs)
        {
            if (job.Request == null)
            {
                job.Parsed = true;
                continue;
            }

            if (job.Request.error != null)
            {
                job.Reason = "its manifest could not be read: " + job.Request.error;
                job.Parsed = true;
                continue;
            }

            byte[] body = job.Request.downloadHandler.data;

            if (body == null || body.Length == 0)
            {
                job.Reason = "its manifest was empty";
                job.Parsed = true;
                continue;
            }

            if (body.Length > MaxManifestBytes)
            {
                job.Reason = "its manifest is larger than "
                    + (MaxManifestBytes / 1024) + " KB";
                job.Parsed = true;
                continue;
            }

            job.Body  = body;
            anyQueued = true;
            ThreadPool.QueueUserWorkItem(ParseManifest, job);
        }

        if (anyQueued) yield return WaitForParses(jobs);

        foreach (LinkJob job in jobs)
        {
            if (job.Request != null)
            {
                job.Request.Dispose();
                job.Request = null;
            }

            string link = "";

            if (!string.IsNullOrEmpty(job.Download))
            {
                link = TrustedUrl(job.Download);
                if (string.IsNullOrEmpty(link))
                    job.Reason = "its download link is not on github or nexus";
            }

            if (string.IsNullOrEmpty(link)) link = TrustedUrl(job.HomePage);

            links[job.Id] = link;
            if (string.IsNullOrEmpty(link)) LogNoLink(job.Id, job.Reason);
        }
    }

    // One frame per poll, which is why the requests are started together. Each
    // carries its own timeout, so this loop needs no deadline.
    private static IEnumerator WaitForRequests(List<LinkJob> jobs)
    {
        while (true)
        {
            bool pending = false;

            foreach (LinkJob job in jobs)
            {
                if (job.Operation != null && !job.Operation.isDone)
                {
                    pending = true;
                    break;
                }
            }

            if (!pending) yield break;
            yield return null;
        }
    }

    // Nothing bounds a pool thread, so a worker that died without setting its flag
    // would hang the scan. Past the deadline the jobs still waiting count as no
    // link.
    //
    // A late worker then writes to a job nobody is waiting on. The writes are
    // single reference assignments and a late link is still filtered by TrustedUrl.
    private static IEnumerator WaitForParses(List<LinkJob> jobs)
    {
        float deadline = Time.realtimeSinceStartup + ParseWaitSeconds;

        while (true)
        {
            bool pending = false;

            foreach (LinkJob job in jobs)
            {
                if (!job.Parsed)
                {
                    pending = true;
                    break;
                }
            }

            if (!pending) yield break;

            if (Time.realtimeSinceStartup >= deadline)
            {
                foreach (LinkJob job in jobs)
                {
                    if (job.Parsed) continue;

                    job.Reason = "its manifest did not finish parsing in time";
                    job.Parsed = true;
                }

                yield break;
            }

            yield return null;
        }
    }

    // Runs on a pool thread. Touches no Unity API and no logger: it reads the byte
    // array it was handed and writes back plain fields. Parsed is set last and in a
    // finally, so the coroutine is never left waiting on a thrown parse.
    private static void ParseManifest(object state)
    {
        var job = (LinkJob)state;

        try
        {
            string text = Encoding.UTF8.GetString(job.Body);
            job.Body = null;

            List<Dictionary<string, string>> releases = ReadReleases(text);
            if (releases.Count == 0)
            {
                job.Reason = "its manifest lists no releases";
                return;
            }

            foreach (Dictionary<string, string> rel in releases)
            {
                string relId, relVersion, download;
                rel.TryGetValue("Id", out relId);
                rel.TryGetValue("Version", out relVersion);
                rel.TryGetValue("DownloadUrl", out download);

                if (!string.Equals(relId, job.Id, StringComparison.Ordinal)) continue;
                if (!string.Equals(relVersion, job.Version, StringComparison.Ordinal)) continue;

                job.Download = download;
                return;
            }

            job.Reason = "its manifest lists no release for version " + job.Version;
        }
        catch (Exception e)
        {
            job.Reason = "its manifest could not be read: " + e.Message;
        }
        finally
        {
            job.Parsed = true;
        }
    }

    private static void LogNoLink(string modId, string reason)
    {
        Main.ModEntry.Logger.Log($"[ModSync] No link for {modId}: {reason}.");
    }

    // Reader for the one manifest shape UMM repositories use:
    //   { "Releases": [ { "Id": .., "Version": .., "DownloadUrl": .. }, ... ] }
    //
    // UnityEngine.JsonUtility is forwarded from a module this project does not
    // reference. Deliberately not a general JSON parser. Escapes are honoured, so a
    // brace inside a value cannot end an object early, and a non-string value is
    // skipped rather than mistaken for the next key.
    private static List<Dictionary<string, string>> ReadReleases(string text)
    {
        var releases = new List<Dictionary<string, string>>();
        if (string.IsNullOrEmpty(text)) return releases;

        int i = text.IndexOf("\"Releases\"", StringComparison.Ordinal);
        if (i < 0) return releases;

        i = text.IndexOf('[', i);
        if (i < 0) return releases;

        Dictionary<string, string> current = null;
        string pendingKey = null;
        int depth = 0;

        for (i++; i < text.Length; i++)
        {
            char c = text[i];

            if (c == '\"')
            {
                bool isValue = PrecededByColon(text, i);
                string s = ReadJsonString(text, ref i);

                if (depth != 1) continue;

                if (isValue)
                {
                    if (current != null && pendingKey != null) current[pendingKey] = s;
                    pendingKey = null;
                }
                else
                {
                    pendingKey = s;
                }
                continue;
            }

            if (c == '{')
            {
                depth++;
                if (depth == 1)
                {
                    current = new Dictionary<string, string>();
                    pendingKey = null;
                }
                continue;
            }

            if (c == '}')
            {
                depth--;
                if (depth == 0 && current != null)
                {
                    releases.Add(current);
                    current = null;
                }
                continue;
            }

            if (c == ']' && depth == 0) break;
        }

        return releases;
    }

    // True when the nearest non-space character before this quote is a colon, so
    // what follows is a value rather than a key.
    private static bool PrecededByColon(string text, int quote)
    {
        for (int j = quote - 1; j >= 0; j--)
        {
            char c = text[j];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') continue;
            return c == ':';
        }
        return false;
    }

    // Starts at the opening quote and leaves the index on the closing quote.
    private static string ReadJsonString(string text, ref int i)
    {
        var sb = new StringBuilder();

        for (i++; i < text.Length; i++)
        {
            char c = text[i];

            if (c == '\\')
            {
                i++;
                if (i >= text.Length) break;

                char e = text[i];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        int code;
                        if (i + 4 < text.Length
                            && int.TryParse(text.Substring(i + 1, 4), NumberStyles.HexNumber,
                                            CultureInfo.InvariantCulture, out code))
                        {
                            sb.Append((char)code);
                            i += 4;
                        }
                        break;
                    default: sb.Append(e); break; // covers escaped quote, slash, backslash
                }
                continue;
            }

            if (c == '\"') return sb.ToString();
            sb.Append(c);
        }

        return sb.ToString();
    }

    // Only pass through github / nexus homepages; the bot keeps its curated link
    // for anything else (or fills it in manually once).
    private static string TrustedUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        try
        {
            string host = new Uri(url).Host.ToLowerInvariant();
            if (host == "github.com" || host == "www.github.com" ||
                host == "nexusmods.com" || host == "www.nexusmods.com")
                return url;
        }
        catch { }
        return "";
    }

    // JSON forbids a raw character below 0x20 inside a string, so a display name
    // carrying a newline or a tab would produce a body the bot rejects.
    private static string Esc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";

        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"':  sb.Append("\\\""); break;
                case '\n': sb.Append("\\n");  break;
                case '\r': sb.Append("\\r");  break;
                case '\t': sb.Append("\\t");  break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else         sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }
}

// The mod's game-side component: Unity lifecycle, the HTTP listener and the
// loopback guard. The routes, the bot address policy, the session config and the
// job board each live in a GRDNConnectBehaviour.*.cs beside this one.
using System;
using System.Net;
using UnityEngine;

public partial class GRDNConnectBehaviour : MonoBehaviour
{
	private HttpListener _listener;

	// Requests land here from a pool thread and are served in Update, because
	// HandleRequest touches the game and may only run on the main thread.
	private readonly System.Collections.Concurrent.ConcurrentQueue<HttpListenerContext> _inbox =
		new System.Collections.Concurrent.ConcurrentQueue<HttpListenerContext>();

	// cloudflared forwards from loopback, so the local-only check does not bound
	// what the tunnel lets through. Serving the whole queue would hand the frame
	// to whoever is sending; past the limit a caller is told to come back.
	private const int ServedPerFrame = 2;
	private const int InboxLimit     = 32;

	// Counted on the pool thread and reported from Update: the UMM logger is only
	// touched from the main thread.
	private int _refusedRemote;
	private int _refusedBusy;
	private static GRDNConnectBehaviour _instance;
	private static int _activePort = -1;   // port the listener is currently bound to

	// ── Session config, pushed by the bot on /session start ─────────────
	// Static and not cleared on destroy, so it survives a world load.
	private static string _sessionBotUrl    = null;
	private static string _sessionBotSecret = null;

	private void Awake()
	{
		_instance = this;
	}

	// Measured on a client too, which is what catches client-only regressions.
	private void Update()
	{
		PerfMeter.Sample(Time.unscaledDeltaTime);

		ReportRefusals();

		for (int served = 0; served < ServedPerFrame; served++)
		{
			if (!_inbox.TryDequeue(out HttpListenerContext ctx)) break;

			// Read before the handler runs: it closes the response and disposes ctx.
			string perfPath = "/";
			try { perfPath = ctx.Request.Url.AbsolutePath; } catch { }
			var perfSw = System.Diagnostics.Stopwatch.StartNew();

			try { HandleRequest(ctx); }
			catch (Exception ex) { Main.ModEntry.Logger.Error("[GRDNConnect] Unhandled: " + ex.Message); }

			try { PerfMeter.RecordRequest(perfPath, perfSw.ElapsedMilliseconds); } catch { }
		}
	}

	private void Start()
	{
		StartListener(Main.Settings.Port);

		// Session config (botUrl + secret) reaches clients over dv-multiplayer's own
		// packet channel, which needs neither the host's IP nor an open port 7230.
		ConnectMpChannel.TryInit();
		StartCoroutine(RequestClientConfigLoop());

		// Optional CommsRadioAPI integration, compiled and run only when
		// CommsRadioAPI.dll is present in lib/ at build time.
#if COMMS_RADIO_API
		RadioIntegration.TryInit(this);

		// Logged on startup, to confirm radio pushes will carry a Steam ID.
		var (steamId, steamName) = RadioIntegration.GetLocalSteamInfo();
		if (steamId > 0)
			Main.ModEntry.Logger.Log($"[GRDNConnect] Steam identity OK: id={steamId} name={steamName}");
		// Warning already printed inside GetLocalSteamInfo() if steamId == 0.
#endif
	}

	/// <summary>
	/// Synchronous, and safe to call repeatedly. Main.Unload calls it before
	/// Object.Destroy so the port is free if Load runs in the same frame.
	/// </summary>
	internal void StopListener()
	{
		try
		{
			if (_listener != null)
			{
				if (_listener.IsListening) _listener.Stop();
				_listener.Close();
				_listener = null;
				_activePort = -1;

				while (_inbox.TryDequeue(out _)) { }
			}
		}
		catch { }
	}

	/// <summary>Starts or restarts the listener. No-op when already on that
	/// port.</summary>
	private void StartListener(int port)
	{
		if (port == _activePort && _listener?.IsListening == true) return;

		StopListener();

		// ALL of this is inside try/catch so a failure here never prevents
		// RadioIntegration.TryInit() from running in Start().
		try
		{
			_listener = new HttpListener();

			// One prefix, accepting any Host. HttpListener matches a request against
			// its prefixes by the Host header, not by the address it arrived on, and
			// cloudflared forwards the public hostname as Host, so a loopback prefix
			// answers 400 to every request that comes through the tunnel.
			//
			// The socket therefore listens on every interface, and the loopback check
			// at the top of HandleRequest is what keeps the listener local.
			_listener.Prefixes.Add($"http://*:{port}/");

			_listener.Start();
			_activePort = port;
			Main.ModEntry.Logger.Log(
				$"[GRDNConnect] Listening on port {port}; only requests from this PC are answered.");
			BeginAccept();
		}
		catch (Exception ex)
		{
			_activePort = -1;
			_listener   = null;
			Main.ModEntry.Logger.Error($"[GRDNConnect] Failed to start on port {port}: {ex.Message}");
		}
	}

	/// <summary>
	/// From Settings.OnChange. Restarts the listener only when the port actually
	/// changed and is valid, and pushes the live radio channel list.
	/// </summary>
	internal static void ApplySettingsChange()
	{
		if (_instance == null) return;

		int newPort = Main.Settings.Port;
		if (newPort >= 1024 && newPort <= 65535 && newPort != _activePort)
			_instance.StartListener(newPort);

#if COMMS_RADIO_API
		RadioIntegration.UpdateChannelsFromJson(HostConfig.RadioChannelsJson);
#endif
	}

	// ConnectMpChannel is the only file allowed to name MPAPI types.
	internal static bool IsHostOrSingleplayer() => ConnectMpChannel.IsHostOrSingleplayer();

	private void OnDestroy()
	{
		if (_instance == this) _instance = null;
		StopListener();
	}

	// Asks for the next request. BeginGetContext completes on a pool thread, so an
	// idle listener costs the frame nothing.
	private void BeginAccept()
	{
		// IsListening throws once the listener is disposed, so the read is inside
		// the try as well. A null or stopped listener ends the loop.
		try
		{
			HttpListener listener = _listener;
			if (listener != null && listener.IsListening)
				listener.BeginGetContext(OnContext, listener);
		}
		catch { }
	}

	// Pool thread. Nothing from here down may touch the game or the UMM logger.
	private void OnContext(IAsyncResult async)
	{
		var listener = (HttpListener)async.AsyncState;

		HttpListenerContext ctx;
		try { ctx = listener.EndGetContext(async); }
		catch
		{
			// A client that drops mid-handshake throws here, and that must not stop
			// the listener. BeginAccept decides whether there is still one to use.
			BeginAccept();
			return;
		}

		try { Triage(ctx); }
		catch { }

		BeginAccept();
	}

	// Pool thread. Answers what needs no game state and queues the rest, so a
	// LAN scan and a flood both cost the frame nothing.
	private void Triage(HttpListenerContext ctx)
	{
		if (!IsLocalRequest(ctx.Request.RemoteEndPoint))
		{
			System.Threading.Interlocked.Increment(ref _refusedRemote);
			SendJson(ctx.Response, 403, "");
			return;
		}

		if (_inbox.Count >= InboxLimit)
		{
			System.Threading.Interlocked.Increment(ref _refusedBusy);
			SendJson(ctx.Response, 503, "{\"error\":\"Busy\"}");
			return;
		}

		_inbox.Enqueue(ctx);
	}

	// IPAddress.IsLoopback returns false for an IPv4-mapped IPv6 address such as
	// ::ffff:127.0.0.1, which is how an IPv4 connection is reported on a dual
	// stack socket, so the address is unmapped before the test. IsLoopback then
	// covers all of 127.0.0.0/8 and ::1.
	private static bool IsLocalRequest(IPEndPoint remote)
	{
		IPAddress addr = remote?.Address;
		if (addr == null) return false;

		if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();

		return IPAddress.IsLoopback(addr);
	}

	// Port 7230 is open on every interface, so a LAN scan could otherwise drive
	// one log write per request. The counts accumulate while the throttle is
	// closed, so waiting loses nothing.
	private static DateTime _lastRemoteRefusalLog = DateTime.MinValue;

	// Main thread: the UMM logger is not touched from the pool thread.
	private void ReportRefusals()
	{
		if (System.Threading.Volatile.Read(ref _refusedRemote) == 0
			&& System.Threading.Volatile.Read(ref _refusedBusy) == 0) return;

		DateTime now = DateTime.UtcNow;
		if (_lastRemoteRefusalLog != DateTime.MinValue
			&& (now - _lastRemoteRefusalLog).TotalSeconds < RefusalLogQuietSeconds)
			return;

		_lastRemoteRefusalLog = now;
		int remote = System.Threading.Interlocked.Exchange(ref _refusedRemote, 0);
		int busy   = System.Threading.Interlocked.Exchange(ref _refusedBusy, 0);

		if (remote > 0)
			Main.ModEntry.Logger.Warning(
				$"[GRDNConnect] Refused {remote} request(s) from off this PC. Port "
				+ _activePort + " answers local callers only.");

		if (busy > 0)
			Main.ModEntry.Logger.Warning(
				$"[GRDNConnect] Answered {busy} request(s) with 503: more than "
				+ InboxLimit + " were already waiting.");
	}
}

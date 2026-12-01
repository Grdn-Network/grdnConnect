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
	private static GRDNConnectBehaviour _instance;
	private static int _activePort = -1;   // port the listener is currently bound to

	// ── Session config: pushed by the bot on /session start ─────────────────
	// Static and not cleared on destroy, so the config survives a world load. It
	// lasts as long as the game process, and every push replaces it.
	private static string _sessionBotUrl    = null;
	private static string _sessionBotSecret = null;

	private void Awake()
	{
		_instance = this;
	}

	// The lag meter samples every frame: pure math, no allocations, no host check
	// (local frame time is worth measuring wherever this component lives, and a
	// client-side reading is exactly what catches client-only regressions).
	private void Update()
	{
		PerfMeter.Sample(Time.unscaledDeltaTime);

		while (_inbox.TryDequeue(out HttpListenerContext ctx))
		{
			// Read before the handler runs: it closes the response and disposes the
			// context.
			string perfPath = "/";
			try { perfPath = ctx.Request.Url.AbsolutePath; } catch { }
			var perfSw = System.Diagnostics.Stopwatch.StartNew();

			try { HandleRequest(ctx); }
			catch (Exception ex) { Main.ModEntry.Logger.Error("[GRDNConnect] Unhandled: " + ex.Message); }

			// The handler runs inline here, so this is the time the frame paid for it.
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

		// Verify the Steam identity on startup. The result is logged, to confirm
		// radio pushes will carry a Steam ID without needing to trigger a swap first.
		var (steamId, steamName) = RadioIntegration.GetLocalSteamInfo();
		if (steamId > 0)
			Main.ModEntry.Logger.Log($"[GRDNConnect] Steam identity OK: id={steamId} name={steamName}");
		// Warning already printed inside GetLocalSteamInfo() if steamId == 0.
#endif
	}

	/// <summary>
	/// Stops the HTTP listener immediately (synchronous). Safe to call multiple times.
	/// Called from Main.Unload() BEFORE Object.Destroy() so the port is free when
	/// Load() runs in the same frame and creates a fresh instance.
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

	/// <summary>
	/// Starts (or restarts) the HTTP listener on the given port.
	/// No-op if the listener is already running on that port.
	/// </summary>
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
	/// Called from Settings.OnChange(). Applies the port change and the live
	/// radio channel list.
	/// Restarts the listener only if the port actually changed and is valid.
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

	// The session role lives in ConnectMpChannel, which is the only file allowed to
	// name MPAPI types, and is kept current by the MPAPI session events.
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
		HttpListener listener = _listener;
		if (listener == null || !listener.IsListening) return;

		try { listener.BeginGetContext(OnContext, listener); }
		catch { }
	}

	// Pool thread. Queues the request for Update and asks for the next one, so a
	// second request is accepted while the first waits for a frame. Nothing here
	// may touch the game.
	private void OnContext(IAsyncResult async)
	{
		var listener = (HttpListener)async.AsyncState;

		try { _inbox.Enqueue(listener.EndGetContext(async)); }
		catch { return; }

		BeginAccept();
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
	// one log write per request. Throttled on the same quiet period as the
	// session-config refusals.
	private static DateTime _lastRemoteRefusalLog = DateTime.MinValue;

	private static void LogRefusedRemoteRequest()
	{
		DateTime now = DateTime.UtcNow;
		if (_lastRemoteRefusalLog != DateTime.MinValue
			&& (now - _lastRemoteRefusalLog).TotalSeconds < RefusalLogQuietSeconds)
			return;

		_lastRemoteRefusalLog = now;
		Main.ModEntry.Logger.Warning(
			"[GRDNConnect] Refused a request that did not come from this PC. Port "
			+ _activePort + " answers local callers only.");
	}
}

// Session config: what the bot pushes to the host, what the host passes to its
// clients, and the client side of a relayed bot call.

using System.Collections;
using UnityEngine;

public partial class GRDNConnectBehaviour
{
	/// <summary>
	/// Host side: what to hand a client that asks for session config. Reads the raw
	/// session/settings values, never ActiveBotUrl, because that falls back to the
	/// public default and would hand clients a URL with no matching secret.
	/// </summary>
	internal static (bool sessionActive, string channelsJson) GetSessionConfigForClients() =>
		(HostHasBotConfig,
		 RadioIntegration.SessionChannelsJson ?? HostConfig.RadioChannelsJson ?? "[]");

	/// <summary>
	/// True once this host can reach the bot, which is what "an ops session is open"
	/// means from a client's point of view. A client is told this rather than
	/// being given the URL and token.
	/// </summary>
	private static bool HostHasBotConfig =>
		!string.IsNullOrEmpty(_sessionBotUrl ?? HostConfig.BotUrl)
		&& !string.IsNullOrEmpty(_sessionBotSecret ?? HostConfig.BotSecret);

	/// <summary>
	/// Client side: config just arrived from the host over the packet channel.
	/// An empty botUrl means the host has not started an ops session yet, so the
	/// stored config is kept and the retry loop asks again.
	/// </summary>
	internal static void ApplySessionConfigFromHost(bool sessionActive, string channelsJson)
	{
		if (!sessionActive)
		{
			Main.LogVerbose("[GRDNConnect] Host has no ops session yet, will ask again.");
			return;
		}

		_clientSessionActive = true;

		// Channels ride along with the config, so a client needs no bot access to
		// fill its radio dial.
		RadioIntegration.ApplyChannelsJson(channelsJson);

		Main.ModEntry.Logger.Log("[GRDNConnect] Client session config received.");
	}

	/// <summary>
	/// Client side: true once the host has reported an open ops session, which is
	/// when a radio action is worth relaying.
	/// </summary>
	private static bool _clientSessionActive;

	/// <summary>
	/// Client side: forget what the previous host reported. Called when a client
	/// session starts or stops, so reconnecting to a different host starts clean
	/// instead of inheriting "already configured" or "refused on version".
	/// </summary>
	internal static void ResetClientSessionState() => _clientSessionActive = false;

	/// <summary>
	/// Host side: run a bot call a client asked for, then send the answer back.
	/// The route was checked against BotCall's allowlist before this is reached.
	/// </summary>
	/// <remarks>
	/// The player is passed as object, not an MPAPI type: this file has to compile
	/// without MultiplayerAPI.dll, so only ConnectMpChannel may name those types.
	/// </remarks>
	internal static void RelayBotCallForClient(
		object sender, string senderName, byte requestId, string route, string bodyJson)
	{
		if (_instance == null)
		{
			ConnectMpChannel.SendRelayResult(sender, requestId, false, "", "host mod not running");
			return;
		}

		_instance.StartCoroutine(RelayBotCall(sender, senderName, requestId, route, bodyJson));
	}

	private static IEnumerator RelayBotCall(
		object sender, string senderName, byte requestId, string route, string bodyJson)
	{
		var result = new BotCallResult();
		yield return BotCall.PostDirect(route, bodyJson, result);

		// senderName is the player dv-mp authenticated, logged next to the request.
		// The body still carries whatever identity the client claimed, which MPAPI
		// gives the host no way to verify.
		Main.LogVerbose(
			$"[GRDNConnect] relayed {route} for {senderName}: " +
			(result.Ok ? "ok" : $"failed ({result.Error})"));

		ConnectMpChannel.SendRelayResult(
			sender, requestId, result.Ok, result.ResponseJson, result.Error);
	}

	// ── Client config request loop ────────────────────────────────────────────
	// Asks the host over the DVMP packet channel until it confirms a session. One
	// small packet per retry, and the host also broadcasts on /session start, so
	// this is mostly a safety net for a client that connected before the packet
	// handler was registered.
	private IEnumerator RequestClientConfigLoop()
	{
		// Let the multiplayer session settle before the first ask.
		yield return new WaitForSeconds(8f);

		for (int attempt = 0; attempt < 40; attempt++)
		{
			// Stop once the host has confirmed a session.
			if (_clientSessionActive) yield break;

			// Version refusal is terminal. Neither build changes mid-session, so
			// asking again cannot help. The handler has already logged what to do.
			if (ConnectMpChannel.ProtocolMismatch) yield break;

			// Hosting or singleplayer: the bot pushes straight to this instance.
			if (IsHostOrSingleplayer()) yield break;

			ConnectMpChannel.RequestSessionConfig();
			yield return new WaitForSeconds(15f);
		}

		Main.ModEntry.Logger.Warning(
			"[GRDNConnect] Never received session config from the host. " +
			"Is GRDNConnect installed and an ops session started there?");
	}
}

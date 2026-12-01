// Which bot address this host will talk to, and the throttled logs that say
// when one was refused.

using System;
using System.Collections.Generic;
using System.Linq;

public partial class GRDNConnectBehaviour
{
	/// <summary>
	/// The bot's base URL for this session.
	/// Priority: session-config push → connect.cfg → public default (GRDNDefaults.BotUrl).
	/// A pushed address has already been checked against the pinned bots; a cfg
	/// address is checked here, by the same rule.
	/// </summary>
	internal static string ActiveBotUrl =>
		!string.IsNullOrEmpty(_sessionBotUrl) ? _sessionBotUrl : ConfiguredOrDefaultBotUrl;

	/// <summary>
	/// connect.cfg's bot_url when it parses and is a safe address, otherwise the
	/// compiled default. Anything else is skipped and logged once per load.
	/// </summary>
	private static string ConfiguredOrDefaultBotUrl
	{
		get
		{
			if (string.IsNullOrEmpty(HostConfig.BotUrl)) return GRDNDefaults.BotUrl;

			if (Uri.TryCreate(HostConfig.BotUrl, UriKind.Absolute, out Uri cfg)
				&& IsSafeBotAddress(cfg))
				return HostConfig.BotUrl;

			LogSkippedCfgAddressOnce();
			return GRDNDefaults.BotUrl;
		}
	}

	/// <summary>
	/// The bot's shared secret for this session.
	/// Priority: session-config push → connect.cfg → none.
	/// No secret is baked into the mod; it arrives at runtime via /session-config.
	/// </summary>
	internal static string ActiveBotSecret =>
		!string.IsNullOrEmpty(_sessionBotSecret)        ? _sessionBotSecret        :
		!string.IsNullOrEmpty(HostConfig.BotSecret)     ? HostConfig.BotSecret     :
		"";

	// Refused session-config pushes are logged once and then throttled. The
	// -connect hostname is public, so without this anyone who knows it could
	// drive one log write per request.
	private static DateTime _lastRefusalLog = DateTime.MinValue;
	private const int RefusalLogQuietSeconds = 60;

	// Said once per load, not per call: the cfg address is read on every bot call.
	private static bool _loggedCfgAddressSkipped;

	/// <summary>
	/// A host accepts a session-config push from its configured bot or from the
	/// official one: connect.cfg's bot_url when the host set a usable one, and
	/// GRDNDefaults.BotUrl. Both, because a stale bot_url would otherwise refuse
	/// the official bot, and the official address alone would refuse a
	/// self-hosted one. Neither is set by whoever sent the push.
	/// <para>
	/// A cfg address counts only when it is https or loopback, so the host token
	/// never travels in cleartext off the machine.
	/// </para>
	/// </summary>
	private static List<Uri> PinnedBots()
	{
		var bots = new List<Uri>(2);
		Uri parsed;

		if (!string.IsNullOrEmpty(HostConfig.BotUrl)
			&& Uri.TryCreate(HostConfig.BotUrl, UriKind.Absolute, out parsed)
			&& IsSafeBotAddress(parsed))
			bots.Add(parsed);

		if (Uri.TryCreate(GRDNDefaults.BotUrl, UriKind.Absolute, out parsed)
			&& !bots.Any(b => SamePlace(b, parsed)))
			bots.Add(parsed);

		return bots;
	}

	/// <summary>
	/// An address the host token may be sent to: loopback, or https. The token
	/// never travels in cleartext off the machine.
	/// </summary>
	private static bool IsSafeBotAddress(Uri u) =>
		u.IsLoopback
		|| string.Equals(u.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

	/// <summary>Same scheme, host and port. Path and query are not compared,
	/// since those stay on the bot's own side.</summary>
	private static bool SamePlace(Uri a, Uri b) =>
		string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
		&& string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
		&& a.Port == b.Port;

	/// <summary>
	/// Scheme, host, port and path rebuilt from the parsed form, so the result
	/// parses the same way wherever it is read again. Authority carries host and
	/// port and never userinfo, which the rebuild therefore drops along with any
	/// query and fragment.
	/// </summary>
	private static string Rebuild(Uri u) =>
		(u.Scheme + "://" + u.Authority + u.AbsolutePath).TrimEnd('/');

	/// <summary>
	/// A pushed botUrl, rebuilt, when it is one of the pinned bots. Null when it
	/// is anything else.
	/// </summary>
	private static string AcceptedBotUrl(string pushedUrl)
	{
		if (!Uri.TryCreate(pushedUrl, UriKind.Absolute, out Uri pushed)) return null;

		foreach (Uri bot in PinnedBots())
			if (SamePlace(pushed, bot)) return Rebuild(pushed);

		return null;
	}

	private static void LogSkippedCfgAddressOnce()
	{
		if (_loggedCfgAddressSkipped) return;
		_loggedCfgAddressSkipped = true;

		Main.ModEntry.Logger.Warning(
			"[GRDNConnect] bot_url in connect.cfg cannot be used: it has to be an " +
			"https address, or a loopback address on this machine. Using " +
			$"{GRDNDefaults.BotUrl} instead. Change the line or remove it.");
	}

	/// <summary>
	/// True when the throttle allows another refusal line. Every refusal shares it,
	/// so the rate holds however many reasons there are to refuse.
	/// </summary>
	private static bool MayLogRefusal()
	{
		DateTime now = DateTime.UtcNow;
		if (_lastRefusalLog != DateTime.MinValue
			&& (now - _lastRefusalLog).TotalSeconds < RefusalLogQuietSeconds)
			return false;

		_lastRefusalLog = now;
		return true;
	}

	private static void LogIncompletePush()
	{
		if (!MayLogRefusal()) return;

		Main.ModEntry.Logger.Warning(
			"[GRDNConnect] Dropped a /session-config push: it carried only one of the " +
			"bot address and the token. The bot address and token are unchanged.");
	}

	private static void LogRefusedPush()
	{
		if (!MayLogRefusal()) return;

		List<Uri> bots = PinnedBots();
		string addresses = bots.Count == 0
			? "(no usable bot address)"
			: string.Join(" or ", bots.Select(Rebuild));

		Main.ModEntry.Logger.Warning(
			"[GRDNConnect] Dropped a /session-config push: its botUrl is not " +
			$"{addresses}. The bot address and token are unchanged. If the bot moved, " +
			"set bot_url in connect.cfg to its new address.");
	}
}

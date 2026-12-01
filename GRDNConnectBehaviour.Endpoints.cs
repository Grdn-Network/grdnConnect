// The HTTP routes and the hand-built JSON they answer with.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using DV.Logic.Job;
using DV.ThingTypes;

public partial class GRDNConnectBehaviour
{
	private void HandleRequest(HttpListenerContext ctx)
	{
		string text = ctx.Request.Url.AbsolutePath.ToLower();
		try
		{
			// The prefix accepts any Host so the tunnel can reach it, which leaves this
			// check as the only thing keeping the listener local. It runs before
			// routing, so it covers every route.
			if (!IsLocalRequest(ctx.Request.RemoteEndPoint))
			{
				LogRefusedRemoteRequest();
				SendJson(ctx.Response, 403, "");
				return;
			}

			// Checked per request, so the role is current rather than fixed at startup.
			if (!IsHostOrSingleplayer())
			{
				SendJson(ctx.Response, 403, "{\"error\":\"Not the host\"}");
				return;
			}

			// Liveness only, so the answer says nothing about the session. Confirms a
			// tunnel reaches the mod (see docs/cloudflare-access.md).
			if (ctx.Request.HttpMethod == "GET" && text == "/ping")
			{
				SendJson(ctx.Response, 200, "{\"ok\":true}");
			}
			else if (ctx.Request.HttpMethod == "GET" && text == "/jobs")
			{
				HandleGetJobs(ctx.Response);
			}
			else if (ctx.Request.HttpMethod == "GET" && text == "/server-info")
			{
				HandleGetServerInfo(ctx.Response);
			}
			else if (ctx.Request.HttpMethod == "GET" && text == "/locos")
			{
				HandleGetLocos(ctx.Response);
			}
			else if (ctx.Request.HttpMethod == "POST" && text == "/complete-job")
			{
				HandleCompleteJob(ctx.Request, ctx.Response);
			}
			else if (ctx.Request.HttpMethod == "POST" && text == "/session-config")
			{
				HandleSessionConfig(ctx.Request, ctx.Response);
			}
			else
			{
				SendJson(ctx.Response, 404, "{\"error\":\"Not found\"}");
			}
		}
		catch (Exception ex)
		{
			Main.ModEntry.Logger.Error("[GRDNConnect] " + ex.Message);
			SendJson(ctx.Response, 500, "{\"error\":\"Internal server error\"}");
		}
	}

	private void HandleGetServerInfo(HttpListenerResponse res)
	{
		string serverName = null;
		string password = null;

		try
		{
			Assembly mpAsm = null;
			foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
			{
				if (asm.GetName().Name.Equals("Multiplayer", StringComparison.OrdinalIgnoreCase))
				{
					mpAsm = asm;
					break;
				}
			}

			if (mpAsm == null)
			{
				Main.ModEntry.Logger.Warning("[GRDNConnect] Multiplayer assembly not found");
			}
			else
			{
				Type settingsType = mpAsm.GetType("Multiplayer.Settings");
				if (settingsType == null)
				{
					Main.ModEntry.Logger.Warning("[GRDNConnect] Multiplayer.Settings type not found");
				}
				else
				{
					// ServerName lives on the Settings instance held by a static field
					// on Multiplayer.Multiplayer, not on the Settings type.
					Type mainType = mpAsm.GetType("Multiplayer.Multiplayer");
					FieldInfo settingsField = mainType?.GetField("Settings",
						BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
					object settingsObj = settingsField?.GetValue(null);

					if (settingsObj == null)
					{
						Main.ModEntry.Logger.Warning("[GRDNConnect] Settings not found on any known type. Check the UMM log");
					}
					else
					{
						// UMM settings use public fields with [Draw], not properties
						serverName = (settingsType.GetField("ServerName", BindingFlags.Public | BindingFlags.Instance)?.GetValue(settingsObj)
							?? settingsType.GetProperty("ServerName", BindingFlags.Public | BindingFlags.Instance)?.GetValue(settingsObj))?.ToString();
						password = (settingsType.GetField("Password", BindingFlags.Public | BindingFlags.Instance)?.GetValue(settingsObj)
							?? settingsType.GetProperty("Password", BindingFlags.Public | BindingFlags.Instance)?.GetValue(settingsObj))?.ToString();
						Main.LogVerbose($"[GRDNConnect] server-info: name='{serverName}' hasPassword={!string.IsNullOrEmpty(password)}");
					}
				}
			}
		}
		catch (Exception ex)
		{
			Main.ModEntry.Logger.Warning("[GRDNConnect] server-info error: " + ex.Message);
		}

		string nameJson = !string.IsNullOrEmpty(serverName) ? $"\"{Escape(serverName)}\"" : "null";
		string passJson = !string.IsNullOrEmpty(password)   ? $"\"{Escape(password)}\"" : "null";

		// interchangeMode stays in the payload, hard-coded false, so the response shape
		// does not change for anything already reading it.
		SendJson(res, 200,
			$"{{\"serverName\":{nameJson},\"password\":{passJson},\"interchangeMode\":false}}");
	}

	private unsafe void HandleGetJobs(HttpListenerResponse res)
	{
		IEnumerable<Job> currentJobsForApi = JobCompletionHelper.GetCurrentJobsForApi();
		List<string> list = new List<string>();
		var live = new HashSet<Job>();

		if (currentJobsForApi != null)
		{
			foreach (Job item in currentJobsForApi)
			{
				live.Add(item);
				string jobState = JobCompletionHelper.GetJobState(item);
				JobDetails det = DetailsFor(item);
				string s = det.Departure ?? "-";
				string s2 = det.Destination ?? "-";
				string[] obj = new string[11]
				{
					"{\"id\":\"",
					Escape(item.ID),
					"\",\"type\":\"",
					null,
					null,
					null,
					null,
					null,
					null,
					null,
					null
				};
				JobType jobType = item.jobType;
				obj[3] = Escape(((object)(*(JobType*)(&jobType))/*cast due to constrained. prefix*/).ToString());
				obj[4] = "\",\"state\":\"";
				obj[5] = Escape(jobState);
				obj[6] = "\",\"departure\":\"";
				obj[7] = Escape(s);
				obj[8] = "\",\"destination\":\"";
				obj[9] = Escape(s2);
				obj[10] = "\"}";
				list.Add(string.Concat(obj));
			}

			// Trimmed here as well as in /locos, which skips its job walk entirely
			// when the live train board is off.
			PruneJobDetails(live);
		}

		SendJson(res, 200, "[" + string.Join(",", list) + "]");
	}

	private void HandleCompleteJob(HttpListenerRequest req, HttpListenerResponse res)
	{
		string json;
		using (StreamReader streamReader = new StreamReader(req.InputStream, Encoding.UTF8))
		{
			json = streamReader.ReadToEnd();
		}
		string jobId = ExtractJsonString(json, "jobId");
		if (string.IsNullOrEmpty(jobId))
		{
			SendJson(res, 400, "{\"ok\":false,\"error\":\"Missing jobId\"}");
			return;
		}

		// Read the job before completing it: TryCompleteJob removes it from
		// currentJobs on success, and the fields are unreadable after that.
		string jobType = null, departure = null, destination = null, cargo = null;
		int carCount = 0;
		Job target = null;
		try
		{
			var jobs = JobCompletionHelper.GetCurrentJobsForApi();
			if (jobs != null)
			{
				foreach (var job in jobs)
				{
					if (job.ID != jobId) continue;

					target = job;
					JobDetails det = DetailsFor(job);
					jobType     = ((object)job.jobType).ToString();
					departure   = det.Departure;
					destination = det.Destination;
					carCount    = det.CarGuids.Count;
					cargo       = det.Cargo;
					break;
				}
			}
		}
		catch { }

		var (ok, error, wage) = JobCompletionHelper.TryCompleteJob(jobId);

		if (ok && target != null) _jobDetails.Remove(target);

		var sb = new StringBuilder();
		sb.Append("{");
		sb.Append($"\"ok\":{(ok ? "true" : "false")}");
		sb.Append($",\"jobId\":\"{Escape(jobId)}\"");
		if (!string.IsNullOrEmpty(error))
			sb.Append($",\"error\":\"{Escape(error)}\"");
		if (ok)
		{
			string wageStr = wage.ToString(System.Globalization.CultureInfo.InvariantCulture);
			sb.Append($",\"jobType\":\"{Escape(jobType ?? "")}\"");
			sb.Append($",\"departure\":\"{Escape(departure ?? "")}\"");
			sb.Append($",\"destination\":\"{Escape(destination ?? "")}\"");
			sb.Append($",\"carCount\":{carCount}");
			sb.Append($",\"cargo\":\"{Escape(cargo ?? "")}\"");
			sb.Append($",\"wage\":{wageStr}");
		}
		sb.Append("}");
		SendJson(res, ok ? 200 : 404, sb.ToString());
	}

	// ── POST /session-config ──────────────────────────────────
	// Body: { "botUrl": "...", "secret": "...", "channels": [...] }
	//
	// "secret" is this host's token and never leaves the host. Held in static
	// fields so the radio modes always have the current address with no UMM entry.
	private void HandleSessionConfig(HttpListenerRequest req, HttpListenerResponse res)
	{
		string json;
		using (var sr = new StreamReader(req.InputStream, Encoding.UTF8))
			json = sr.ReadToEnd();

		string botUrl = ExtractJsonString(json, "botUrl");
		string secret = ExtractJsonString(json, "secret");

		// A config is an address together with the token to use on it. Half a body
		// would pair one with whatever the host already held, so both must be present.
		// An empty secret counts as present and clears the stored token.
		if (string.IsNullOrEmpty(botUrl) || secret == null)
		{
			LogIncompletePush();
			SendJson(res, 400, "{\"error\":\"session config needs both botUrl and secret\"}");
			return;
		}

		// The pushed address is where this host sends its own token, so it has to be a
		// bot this host already knows. A body that fails is dropped whole. What gets
		// stored is rebuilt from the parsed form, so the address checked here and the
		// one later connected to cannot be read differently.
		string accepted = AcceptedBotUrl(botUrl);
		if (accepted == null)
		{
			LogRefusedPush();
			SendJson(res, 403, "{\"error\":\"botUrl is not the configured bot\"}");
			return;
		}

		// The bot also sends "clientSecret". Nothing reads it: a client asks the host
		// to make its bot calls, so the only token in play is this host's.

		_sessionBotUrl = accepted;
		// An empty secret clears the stored token.
		_sessionBotSecret = secret;

		// Safe to call either way: it no-ops when there is no channels key.
		RadioIntegration.UpdateChannelsFromJson(json);

		Main.ModEntry.Logger.Log(
			$"[GRDNConnect] Session config received: url={_sessionBotUrl}");

		// Straight out to any client already connected, who would otherwise hold
		// nothing until their next retry. No-ops when nothing changed.
		ConnectMpChannel.BroadcastSessionConfig(
			HostHasBotConfig,
			RadioIntegration.SessionChannelsJson ?? HostConfig.RadioChannelsJson ?? "[]");

		SendJson(res, 200, "{\"ok\":true}");
	}

	// ── Session config accessors for the MP packet channel ────────────────────

	private void SendJson(HttpListenerResponse res, int code, string json)
	{
		res.StatusCode = code;
		res.ContentType = "application/json";
		byte[] bytes = Encoding.UTF8.GetBytes(json);
		res.ContentLength64 = bytes.Length;
		res.OutputStream.Write(bytes, 0, bytes.Length);
		res.OutputStream.Close();
	}

	private string ExtractJsonString(string json, string key)
	{
		int num = json.IndexOf("\"" + key + "\"", StringComparison.OrdinalIgnoreCase);
		if (num < 0)
		{
			return null;
		}
		num = json.IndexOf(':', num);
		if (num < 0)
		{
			return null;
		}
		num = json.IndexOf('"', num);
		if (num < 0)
		{
			return null;
		}
		int num2 = json.IndexOf('"', num + 1);
		if (num2 < 0)
		{
			return null;
		}
		return json.Substring(num + 1, num2 - num - 1);
	}

	private string Escape(string s)
	{
		return s?.Replace("\\", "\\\\").Replace("\"", "\\\"") ?? "";
	}

	// GET /locos
	// Every locomotive with the jobs on its consist, matched by car GUID.
	// Shape: [{ locoId, locoType, jobs: [{ jobId, type, departure, destination }] }]

	// Polled by the bot, by RemoteDispatch and by any browser tab left on the
	// board, so a short cache makes N pollers cost the same as one. Two seconds is
	// far below the 30 s poll interval, so no poller misses a job change.
	private const float LocosCacheSec = 2f;
}

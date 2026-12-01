// The data behind /locos: every loco, the jobs on its consist, and the per-job
// details each endpoint reports.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Text;
using DV.Logic.Job;
using UnityEngine;

public partial class GRDNConnectBehaviour
{
	/// <summary>
	/// Every spawned locomotive, straight from the game's own registry.
	/// CarSpawner keeps this list live via its spawn/delete events, so reading it
	/// costs nothing: no scene walk, no per-call filtering, and nothing to
	/// invalidate. Replaces FindObjectsOfType&lt;TrainCar&gt;() + an IsLoco filter,
	/// which walked every object in the scene on each call.
	/// Returns an empty list before the world has loaded.
	/// </summary>
	internal static IEnumerable<TrainCar> AllLocos()
	{
		try
		{
			var spawner = CarSpawner.Instance;
			if (spawner?.AllLocos != null) return spawner.AllLocos;
		}
		catch { }
		return Array.Empty<TrainCar>();
	}

	private static string _locosCacheJson;
	private static float  _locosCacheAt = -999f;

	private void HandleGetLocos(HttpListenerResponse res)
	{
		if (_locosCacheJson != null &&
			Time.realtimeSinceStartup - _locosCacheAt < LocosCacheSec)
		{
			SendJson(res, 200, _locosCacheJson);
			return;
		}

		string json = BuildLocosJson();
		_locosCacheJson = json;
		_locosCacheAt   = Time.realtimeSinceStartup;
		SendJson(res, 200, json);
	}

	private string BuildLocosJson()
	{
		var sb = new StringBuilder();
		sb.Append("[");
		bool firstLoco = true;

		try
		{
			// When live train board is disabled, return locos with empty job arrays
			// so the bot falls back to manual /assign entries.
			Dictionary<string, List<Job>> carGuidToJobs = null;
			if (Main.Settings.LiveTrainBoardEnabled)
			{
				carGuidToJobs = new Dictionary<string, List<Job>>();
				var activeJobs = JobCompletionHelper.GetCurrentJobsForApi();
				if (activeJobs != null)
				{
					var live = new HashSet<Job>();

					foreach (var job in activeJobs)
					{
						live.Add(job);
						foreach (var guid in DetailsFor(job).CarGuids)
						{
							if (!carGuidToJobs.TryGetValue(guid, out var jlist))
								carGuidToJobs[guid] = jlist = new List<Job>();
							if (!jlist.Contains(job)) jlist.Add(job);
						}
					}

					PruneJobDetails(live);
				}
				Main.LogVerbose($"[GRDNConnect] /locos: {carGuidToJobs.Count} car GUID(s) mapped");
			}

			foreach (var loco in AllLocos())
			{

				var seenJobIds = new HashSet<string>();
				var locoJobs   = new List<Job>();

				if (carGuidToJobs != null && loco.trainset?.cars != null)
				{
					foreach (var car in loco.trainset.cars)
					{
						var guid = car?.logicCar?.carGuid;
						if (string.IsNullOrEmpty(guid)) continue;
						if (carGuidToJobs.TryGetValue(guid, out var jobs))
							foreach (var job in jobs)
								if (seenJobIds.Add(job.ID)) locoJobs.Add(job);
					}
				}

				if (!firstLoco) sb.Append(",");
				firstLoco = false;

				string locoId   = Escape(loco.ID ?? loco.logicCar?.carGuid ?? "unknown");
				string locoType = Escape(((object)loco.carType).ToString());

				sb.Append($"{{\"locoId\":\"{locoId}\",\"locoType\":\"{locoType}\",\"jobs\":[");
				bool firstJob = true;
				foreach (var job in locoJobs)
				{
					if (!firstJob) sb.Append(",");
					firstJob = false;
					JobDetails det = DetailsFor(job);
					string dep   = Escape(det.Departure   ?? "-");
					string des   = Escape(det.Destination ?? "-");
					string jt    = Escape(((object)job.jobType).ToString());
					string state = Escape(JobCompletionHelper.GetJobState(job) ?? "Unknown");
					string trk   = Escape(det.Track ?? "-");
					string cargo = Escape(det.Cargo ?? "-");
					sb.Append($"{{\"jobId\":\"{Escape(job.ID)}\",\"type\":\"{jt}\",\"state\":\"{state}\"," +
					          $"\"departure\":\"{dep}\",\"destination\":\"{des}\"," +
					          $"\"track\":\"{trk}\",\"cargo\":\"{cargo}\"}}");
				}
				sb.Append("]}");
			}
		}
		catch (Exception ex)
		{
			Main.ModEntry.Logger.Error("[GRDNConnect] /locos error: " + ex.Message);
		}

		sb.Append("]");
		return sb.ToString();
	}

	// Everything the job endpoints report about a job that cannot change once its
	// chain is built. Keyed by the Job itself: DV reuses job IDs, so an ID key can
	// hand a new job the cars of an old one.
	private readonly Dictionary<Job, JobDetails> _jobDetails =
		new Dictionary<Job, JobDetails>();

	private class JobDetails
	{
		public readonly List<string> CarGuids = new List<string>();
		public string Departure;
		public string Destination;
		public string Track;
		public string Cargo;
	}

	// Reads a job once and reuses the result. /jobs, /locos and /complete-job all
	// report the same fields, so whichever asks first warms it for the rest.
	private JobDetails DetailsFor(Job job)
	{
		if (job == null) return new JobDetails();
		if (_jobDetails.TryGetValue(job, out JobDetails cached)) return cached;

		var d = new JobDetails();
		try
		{
			if (job.tasks != null)
				foreach (Task task in job.tasks)
					CollectCarGuids(task, d.CarGuids, 0);

			StationsChainData chain = job.chainData;
			d.Departure   = chain?.chainOriginYardId;
			d.Destination = chain?.chainDestinationYardId;
			d.Track       = FindDestinationTrack(job);
			d.Cargo       = FindCargo(job.tasks);
		}
		catch (Exception ex)
		{
			// A partial read is not cached, so the next request retries.
			Main.ModEntry.Logger.Error($"[GRDNConnect] Job details for {job.ID}: {ex.Message}");
			return d;
		}

		_jobDetails[job] = d;
		Main.LogVerbose($"[GRDNConnect] Job '{job.ID}': {d.CarGuids.Count} car(s)");
		return d;
	}

	// TaskData is the game's own view of a task, so the cars and any nested tasks
	// are read straight off it. The depth cap guards a malformed tree.
	private static void CollectCarGuids(Task task, List<string> guids, int depth)
	{
		if (task == null || depth > 5) return;

		TaskData data = task.GetTaskData();
		if (data == null) return;

		if (data.cars != null)
			foreach (Car car in data.cars)
				if (!string.IsNullOrEmpty(car?.carGuid)) guids.Add(car.carGuid);

		if (data.nestedTasks != null)
			foreach (Task nested in data.nestedTasks)
				CollectCarGuids(nested, guids, depth + 1);
	}

	// Jobs leave currentJobs when they complete, expire or are abandoned.
	private void PruneJobDetails(HashSet<Job> live)
	{
		List<Job> stale = null;
		foreach (Job job in _jobDetails.Keys)
			if (!live.Contains(job)) (stale ??= new List<Job>()).Add(job);

		if (stale == null) return;
		foreach (Job job in stale) _jobDetails.Remove(job);
	}

	// The track and the cargo stay on reflection because the typed TaskData route
	// reports different values: a warehouse task's TaskData carries the warehouse
	// track, which the task object itself does not hold. Each is a field on every
	// task type the game defines, and the lookups are resolved once per type.
	private class TaskMembers
	{
		public FieldInfo DestinationTrack;
		public FieldInfo CargoType;
		public FieldInfo TransportedCargoPerCar;
		public FieldInfo Tasks;
	}

	private static readonly Dictionary<Type, TaskMembers> _taskMembers =
		new Dictionary<Type, TaskMembers>();

	private static TaskMembers MembersFor(Type t)
	{
		if (_taskMembers.TryGetValue(t, out TaskMembers m)) return m;

		const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic
		                      | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
		m = new TaskMembers
		{
			DestinationTrack       = t.GetField("destinationTrack", bf),
			CargoType              = t.GetField("cargoType", bf),
			TransportedCargoPerCar = t.GetField("transportedCargoPerCar", bf),
			Tasks                  = t.GetField("tasks", bf),
		};
		_taskMembers[t] = m;
		return m;
	}

	// ShuntingLoad and ShuntingUnload report the last destination track, where the
	// cars end up after the operation rather than the facility spot. Every other
	// type reports the first.
	private static string FindDestinationTrack(Job job)
	{
		if (job.tasks == null) return null;

		string jobTypeName = ((object)job.jobType).ToString();
		bool wantLast = jobTypeName == "ShuntingLoad" || jobTypeName == "ShuntingUnload";
		return FindTrack(job.tasks, wantLast);
	}

	private static string FindTrack(IEnumerable tasks, bool wantLast)
	{
		string found = null;

		foreach (var task in tasks)
		{
			if (task == null) continue;
			TaskMembers m = MembersFor(task.GetType());

			if (m.DestinationTrack?.GetValue(task) is Track track)
			{
				string id = track.ID?.FullDisplayID;
				if (!string.IsNullOrEmpty(id))
				{
					if (!wantLast) return id;
					found = id;
				}
			}

			if (m.Tasks?.GetValue(task) is IEnumerable nested)
			{
				string inner = FindTrack(nested, wantLast);
				if (inner != null)
				{
					if (!wantLast) return inner;
					found = inner;
				}
			}
		}

		return found;
	}

	private static string FindCargo(IEnumerable tasks)
	{
		if (tasks == null) return null;

		foreach (var task in tasks)
		{
			if (task == null) continue;
			TaskMembers m = MembersFor(task.GetType());

			string named = CargoName(m.CargoType?.GetValue(task));
			if (named != null) return named;

			// A haul task carries one CargoType per car rather than a single value.
			if (m.TransportedCargoPerCar?.GetValue(task) is IEnumerable perCar)
				foreach (object carried in perCar)
				{
					string hauled = CargoName(carried);
					if (hauled != null) return hauled;
				}

			if (m.Tasks?.GetValue(task) is IEnumerable nested)
			{
				string found = FindCargo(nested);
				if (found != null) return found;
			}
		}

		return null;
	}

	// Both spellings of the game's empty cargo value.
	private static string CargoName(object cargo)
	{
		if (cargo == null) return null;
		string s = cargo.ToString();
		return s == "None" || s == "0" ? null : s;
	}
}

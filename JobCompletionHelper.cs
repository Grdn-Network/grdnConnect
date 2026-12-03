using System;
using System.Collections.Generic;
using DV.InventorySystem;
using DV.Logic.Job;
using DV.ThingTypes;
using DV.Utils;
using UnityEngine;

public static class JobCompletionHelper
{
	/// <summary>
	/// Attempts to complete a job by ID.
	/// Returns (true, null, wage) on success, or (false, reason, 0f) on failure.
	/// </summary>
	public static (bool ok, string error, float wage) TryCompleteJob(string jobId)
	{
		try
		{
			JobsManager instance = SingletonBehaviour<JobsManager>.Instance;
			if ((UnityEngine.Object)(object)instance == (UnityEngine.Object)null)
			{
				Debug.LogError((object)"[GRDNConnect] JobsManager.Instance is null.");
				return (false, "JobsManager is not available. Is the game in a loaded save?", 0f);
			}

			foreach (Job currentJob in instance.currentJobs)
			{
				if (currentJob.ID != jobId)
					continue;

				float wage = currentJob.GetWageForTheJob();

				RefreshTaskState(currentJob);
				JobState val = instance.TryToCompleteAJob(currentJob);

				if ((int)val == 2)
				{
					Pay(wage, jobId);
					return (true, null, wage);
				}

				// Relaxed completion: re-attempt after moving cars to destination tracks.
				// On by default, switched off in the UMM settings.
				if (Main.Settings.RelaxedJobCompletion)
				{
					Main.LogVerbose($"[GRDNConnect] Relaxed mode: attempting force-complete for {jobId}");
					if (TryForceCompleteRelaxed(instance, currentJob))
					{
						Pay(wage, jobId);
						return (true, null, wage);
					}
					return (false, RelaxedFailure(currentJob), 0f);
				}

				string reason = ((int)val == 1
					? "Cars are not yet spotted to the required destination track"
					: $"Job validator returned state '{val}'. Cars may not be in the correct position")
					+ DiagSuffix(currentJob);
				Debug.LogWarning((object)$"[GRDNConnect] /complete {jobId} failed (state {val}): {reason}");
				return (false, reason, 0f);
			}

			Debug.LogWarning((object)("[GRDNConnect] Job not found: " + jobId));
			return (false, "Job not found. It may already be completed or expired, or the ID is wrong", 0f);
		}
		catch (Exception ex)
		{
			Debug.LogError((object)("[GRDNConnect] TryCompleteJob threw: " + ex.Message));
			return (false, ex.Message, 0f);
		}
	}

	// The game drives task state only from JobsManager.AdvanceTime, and the job
	// validator just reads it, so a car spotted since the last tick still counts as
	// undelivered. Sequential and parallel tasks pass this down to their children.
	private static void RefreshTaskState(Job job)
	{
		if (job.tasks == null) return;

		foreach (Task task in job.tasks)
			task?.UpdateTaskState();
	}

	// Once every car is on its destination track, what a transport task still wants
	// is one coupled train, stopped, with a handbrake on a car that is not a loco.
	private static string RelaxedFailure(Job job)
	{
		string diag = BuildCompletionDiagnostic(job);
		return string.IsNullOrEmpty(diag)
			? "Cars are at the destination track, so something else is unfinished: couple "
			  + "them into one train, bring it to a stop, and apply a handbrake on one of them"
			: "Cars are not at the destination track (relaxed completion also failed): " + diag;
	}

	/// <summary>
	/// Relaxed completion: teleport each job car to its task's destination track,
	/// then run the normal validator. For when cars are in the right yard but not
	/// spotted to the exact track the job requires.
	/// </summary>
	private static bool TryForceCompleteRelaxed(JobsManager mgr, Job job)
	{
		try
		{
			const System.Reflection.BindingFlags bf =
				System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
				System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.FlattenHierarchy;

			if (job.tasks == null) return false;

			var moves = new List<(Car car, Track dest)>();
			CollectCarMoves(job.tasks, bf, moves);

			if (moves.Count == 0)
			{
				Debug.LogWarning((object)"[GRDNConnect] Relaxed: no car→track moves found");
				return false;
			}

			foreach (var (car, dest) in moves)
			{
				if (dest == null) continue;

				// Both bogies: Car moves CurrentTrack, and the track's own car lists with
				// it, only once the two agree on a track.
				car.UpdateFrontBogieTrack(dest);
				car.UpdateRearBogieTrack(dest);

				Main.LogVerbose($"[GRDNConnect] Relaxed: spotted {car.ID} → {dest.ID?.FullDisplayID ?? "?"}");
			}

			RefreshTaskState(job);
			JobState val = mgr.TryToCompleteAJob(job);
			return (int)val == 2;
		}
		catch (Exception ex)
		{
			Debug.LogError((object)("[GRDNConnect] TryForceCompleteRelaxed: " + ex.Message));
			return false;
		}
	}

	private static void CollectCarMoves(System.Collections.IEnumerable tasks,
		System.Reflection.BindingFlags bf, List<(Car, Track)> moves)
	{
		foreach (var task in tasks)
		{
			if (task == null) continue;
			Type t = task.GetType();

			object destObj = t.GetField("destinationTrack", bf)?.GetValue(task)
			              ?? t.GetProperty("destinationTrack", bf)?.GetValue(task);
			object carsObj = t.GetField("cars", bf)?.GetValue(task)
			              ?? t.GetProperty("cars", bf)?.GetValue(task);

			if (destObj is Track dest && carsObj is System.Collections.IEnumerable cars)
				foreach (var car in cars)
					if (car is Car c) moves.Add((c, dest));

			object sub = t.GetField("tasks", bf)?.GetValue(task)
			          ?? t.GetProperty("tasks", bf)?.GetValue(task);
			if (sub is System.Collections.IEnumerable subTasks)
				CollectCarMoves(subTasks, bf, moves);
		}
	}

	// Lists the job cars whose current track does not match their task's
	// destination. Returns null when it cannot be determined.
	private static string BuildCompletionDiagnostic(Job job)
	{
		try
		{
			const System.Reflection.BindingFlags bf =
				System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
				System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.FlattenHierarchy;
			if (job.tasks == null) return null;

			var moves = new List<(Car, Track)>();
			CollectCarMoves(job.tasks, bf, moves);

			// Keep the LAST destination per car (where it should end up).
			var lastDest = new Dictionary<string, (Car car, Track dest)>();
			foreach (var (car, dest) in moves)
				if (car?.ID != null) lastDest[car.ID] = (car, dest);

			var bad = new List<string>();
			foreach (var kv in lastDest.Values)
			{
				string cur  = kv.car.CurrentTrack?.ID?.FullDisplayID;
				string want = kv.dest?.ID?.FullDisplayID;
				if (!string.Equals(cur, want, StringComparison.Ordinal))
					bad.Add($"{kv.car.ID} needs {want ?? "?"} (on {cur ?? "?"})");
			}
			return bad.Count == 0 ? null : $"{bad.Count} car(s) not spotted: " + string.Join("; ", bad);
		}
		catch { return null; }
	}

	// Either ": <diagnostic>" or an empty string, so a caller can append it as is.
	private static string DiagSuffix(Job job)
	{
		string d = BuildCompletionDiagnostic(job);
		return string.IsNullOrEmpty(d) ? "" : ": " + d;
	}

	private static void Pay(float wage, string jobId)
	{
		Inventory inv = SingletonBehaviour<Inventory>.Instance;
		if ((UnityEngine.Object)(object)inv != (UnityEngine.Object)null)
		{
			inv.SetMoney(inv.PlayerMoney + (double)wage);
			Debug.Log((object)$"[GRDNConnect] Job {jobId} completed. Paid ${wage} to player.");
		}
		else
		{
			Debug.LogWarning((object)"[GRDNConnect] Job completed but Inventory.Instance is null, so the player was not paid.");
		}
	}

	public static IEnumerable<Job> GetCurrentJobsForApi()
	{
		return SingletonBehaviour<JobsManager>.Instance?.currentJobs;
	}

	public static string GetJobState(Job job)
	{
		return ((job != null) ? ((object)job.State).ToString() : null) ?? "Unknown";
	}
}

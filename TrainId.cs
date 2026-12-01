// Turns a car ID into the train number the bot keys on. Shared by the radio, crew
// mode and the stats tracker, which each did it with their own Regex.

internal static class TrainId
{
	// The run of digits at the end of a car ID, or null when it does not end in
	// one. Callers pick their own fallback. Only ASCII digits count, which is what
	// every DV car ID uses.
	internal static string TrailingDigits(string id)
	{
		if (string.IsNullOrEmpty(id)) return null;

		int start = id.Length;
		while (start > 0 && id[start - 1] >= '0' && id[start - 1] <= '9') start--;

		return start == id.Length ? null : id.Substring(start);
	}
}

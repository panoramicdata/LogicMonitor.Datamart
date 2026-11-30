namespace LogicMonitor.Datamart;

/// <summary>
/// Constants for controlling loop execution intervals.
/// </summary>
public static class LoopIntervals
{
	/// <summary>
	/// Indicates the loop should execute exactly once and then stop.
	/// </summary>
	public static int ExecuteOnce => -1;

	/// <summary>
	/// Indicates the loop should execute immediately without delay.
	/// </summary>
	public static int Immediately => 0;
}

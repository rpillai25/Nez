#if DEBUG
namespace Nez
{
	/// <summary>
	/// A debug-build tool that can freeze the whole game and draw over the finished frame. Assign one to
	/// <see cref="Core.DebugFrameOverlay"/>. Fixed-step mode only (<see cref="Core.UseFixedTimeStep"/>).
	/// </summary>
	public interface IDebugFrameOverlay
	{
		/// <summary>
		/// Called once per rendered frame right after <see cref="Input.Update"/>, before anything else runs.
		/// Returning true skips the rest of the frame's update: simulation steps, the presentation pass, scene
		/// swaps and the debug console. Drawing carries on, so the last state stays on screen.
		/// </summary>
		bool Update();

		/// <summary>
		/// Called at the end of every draw with the finished frame in the back buffer, in back buffer pixels.
		/// </summary>
		void Render();
	}
}
#endif

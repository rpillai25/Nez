using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Graphics;
using System.Collections;
using Nez.Systems;
using Nez.Console;
using Nez.Tweens;
using Nez.Timers;
using Nez.BitmapFonts;
using Nez.Textures;
using System.Diagnostics;


[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Nez.ImGui")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Nez.Persistence")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("StickBoy")]

namespace Nez
{
	public class Core : Game
	{
		/// <summary>
		/// core emitter. emits only Core level events.
		/// </summary>
		public static Emitter<CoreEvents> Emitter;

		/// <summary>
		/// enables/disables if we should quit the app when escape is pressed
		/// </summary>
		public static bool ExitOnEscapeKeypress = true;

		/// <summary>
		/// enables/disables pausing when focus is lost. No update or render methods will be called if true when not in focus.
		/// </summary>
		public static bool PauseOnFocusLost = true;

		/// <summary>
		/// enables/disables debug rendering
		/// </summary>
		public static bool DebugRenderEnabled = false;

		/// <summary>
		/// when true the simulation (global managers + Scene.Update) advances only in whole steps of
		/// <see cref="FixedStepSeconds"/>, driven by a wall-clock accumulator, and UI/presentation code runs once per
		/// rendered frame via <see cref="Scene.PresentationUpdate"/>. Off by default so existing games are unaffected.
		/// </summary>
		public static bool UseFixedTimeStep = false;

		/// <summary>
		/// length of one simulation step when <see cref="UseFixedTimeStep"/> is enabled
		/// </summary>
		public static float FixedStepSeconds = 1f / 60f;

		/// <summary>
		/// multiplier applied to wall-clock time before it is converted into simulation steps. 2 runs the simulation
		/// twice as fast without changing the per-step delta (unlike Time.TimeScale). Fixed-step mode only.
		/// </summary>
		public static float SimulationSpeed = 1f;

		/// <summary>
		/// upper bound on accumulator-driven steps per rendered frame. Protects against catch-up spirals after a hitch
		/// or while the window is occluded; the backlog is dropped instead. Fixed-step mode only.
		/// </summary>
		public static int MaxStepsPerFrame = 6;

		/// <summary>
		/// when true the accumulator produces no steps (the simulation freezes) while the presentation pass keeps
		/// running so UI and camera stay responsive. <see cref="PendingExtraSteps"/> still runs. Fixed-step mode only.
		/// </summary>
		public static bool SimulationSuspended = false;

		/// <summary>
		/// extra simulation steps requested on top of the accumulator (e.g. a replay seek). They are consumed in
		/// per-frame bursts bounded by <see cref="ExtraStepWallBudgetSeconds"/> so rendering never starves. At least one
		/// pending step runs per frame. Fixed-step mode only.
		/// </summary>
		public static long PendingExtraSteps = 0;

		/// <summary>
		/// wall-clock budget per frame for servicing <see cref="PendingExtraSteps"/>
		/// </summary>
		public static float ExtraStepWallBudgetSeconds = 0.030f;

		/// <summary>
		/// share of the main thread a burst of <see cref="PendingExtraSteps"/> may use, in (0, 1]. Below 1 the thread
		/// sleeps after each burst that leaves steps pending, for busy * (1 - duty) / duty (see
		/// <see cref="FixedStepScheduler.ComputeRestSeconds"/>), so a long seek runs at that fraction of one core
		/// instead of pegging it. 1 (the default) never rests. Fixed-step mode only.
		/// </summary>
		public static float ExtraStepDutyCycle = 1f;

		/// <summary>
		/// total simulation steps run by this process (fixed-step mode only)
		/// </summary>
		public static long SimulationStepCount = 0;

		/// <summary>
		/// true while a simulation step is executing, false during the presentation pass. Lets game code assert that
		/// input polling never happens inside the simulation.
		/// </summary>
		public static bool IsInSimulationStep = false;

		/// <summary>
		/// when true, purely visual per-step work (particle simulation, floating text, sort-depth updates) may be skipped
		/// by components that check it. Games set this while fast-forwarding through steps nobody will see (a replay
		/// seek) so each step costs less; nothing that influences the simulation may honor this flag.
		/// </summary>
		public static bool CosmeticUpdatesSuspended = false;

#if DEBUG
		/// <summary>
		/// debug builds only: a tool that can freeze whole frames and draw over the finished image (see
		/// <see cref="IDebugFrameOverlay"/>). Null by default.
		/// </summary>
		public static IDebugFrameOverlay DebugFrameOverlay;
#endif

		float _fixedStepAccumulator;
		readonly Stopwatch _extraStepStopwatch = new Stopwatch();

		/// <summary>
		/// global access to the graphicsDevice
		/// </summary>
		public new static GraphicsDevice GraphicsDevice;

		/// <summary>
		/// global content manager for loading any assets that should stick around between scenes
		/// </summary>
		public new static NezContentManager Content;

		/// <summary>
		/// default SamplerState used by Materials. Note that this must be set at launch! Changing it after that time will result in only
		/// Materials created after it was set having the new SamplerState
		/// </summary>
		public static SamplerState DefaultSamplerState = new SamplerState
		{
			Filter = TextureFilter.Point
		};

		/// <summary>
		/// default wrapped SamplerState. Determined by the Filter of the defaultSamplerState.
		/// </summary>
		/// <value>The default state of the wraped sampler.</value>
		public static SamplerState DefaultWrappedSamplerState =>
			DefaultSamplerState.Filter == TextureFilter.Point
				? SamplerState.PointWrap
				: SamplerState.LinearWrap;

		/// <summary>
		/// default GameServiceContainer access
		/// </summary>
		/// <value>The services.</value>
		public new static GameServiceContainer Services => ((Game)_instance).Services;

		/// <summary>
		/// provides access to the single Core/Game instance
		/// </summary>
		public static Core Instance => _instance;

		/// <summary>
		/// facilitates easy access to the global Content instance for internal classes
		/// </summary>
		internal static Core _instance;

#if DEBUG
		internal static long drawCalls;
		TimeSpan _frameCounterElapsedTime = TimeSpan.Zero;
		int _frameCounter = 0;
		string _windowTitle;
#endif

		Scene _scene;
		Scene _nextScene;
		internal SceneTransition _sceneTransition;
		public SceneTransition SceneTransition => _sceneTransition;

		/// <summary>
		/// used to coalesce GraphicsDeviceReset events
		/// </summary>
		ITimer _graphicsDeviceChangeTimer;

		// globally accessible systems
		FastList<GlobalManager> _globalManagers = new FastList<GlobalManager>();
		CoroutineManager _coroutineManager = new CoroutineManager();
		TimerManager _timerManager = new TimerManager();


		/// <summary>
		/// The currently active Scene. Note that if set, the Scene will not actually change until the end of the Update
		/// </summary>
		public static Scene Scene
		{
			get => _instance._scene;
			set
			{
				Insist.IsNotNull(value, "Scene cannot be null!");

				// handle our initial Scene. If we have no Scene and one is assigned directly wire it up
				if (_instance._scene == null)
				{
					_instance._scene = value;
					_instance.OnSceneChanged();
					_instance._scene.Begin();
				}
				else
				{
					_instance._nextScene = value;
				}
			}
		}


		public Core(int width = 1280, int height = 720, bool isFullScreen = false, string windowTitle = "Nez", string contentDirectory = "Content", bool hardwareModeSwitch = true)
		{
#if DEBUG
			_windowTitle = windowTitle;
#endif

			_instance = this;
			Emitter = new Emitter<CoreEvents>(new CoreEventsComparer());

			var graphicsManager = new GraphicsDeviceManager(this)
			{
				PreferredBackBufferWidth = width,
				PreferredBackBufferHeight = height,
				IsFullScreen = isFullScreen,
				SynchronizeWithVerticalRetrace = true,
#if MONOGAME_38
				HardwareModeSwitch = hardwareModeSwitch,
				PreferHalfPixelOffset = true
#endif
			};
			graphicsManager.DeviceReset += OnGraphicsDeviceReset;
			graphicsManager.PreferredDepthStencilFormat = DepthFormat.Depth24Stencil8;

			Screen.Initialize(graphicsManager);
			Window.ClientSizeChanged += OnGraphicsDeviceReset;
			Window.OrientationChanged += OnOrientationChanged;

			base.Content.RootDirectory = contentDirectory;
			Content = new NezGlobalContentManager(Services, base.Content.RootDirectory);
			IsMouseVisible = true;
			IsFixedTimeStep = false;

			// setup systems
			RegisterGlobalManager(_coroutineManager);
			RegisterGlobalManager(new TweenManager());
			RegisterGlobalManager(_timerManager);
			RegisterGlobalManager(new RenderTarget());
		}

		void OnOrientationChanged(object sender, EventArgs e)
		{
			Emitter.Emit(CoreEvents.OrientationChanged);
		}

		/// <summary>
		/// this gets called whenever the screen size changes
		/// </summary>
		/// <param name="sender">Sender.</param>
		/// <param name="e">E.</param>
		protected void OnGraphicsDeviceReset(object sender, EventArgs e)
		{
			// we coalese these to avoid spamming events
			if (_graphicsDeviceChangeTimer != null)
			{
				_graphicsDeviceChangeTimer.Reset();
			}
			else
			{
				_graphicsDeviceChangeTimer = Schedule(0.05f, false, this, t =>
				{
					(t.Context as Core)._graphicsDeviceChangeTimer = null;
					Emitter.Emit(CoreEvents.GraphicsDeviceReset);
				});
			}
		}


		#region Passthroughs to Game

		public new static void Exit()
		{
			((Game)_instance).Exit();
		}

		#endregion


		#region Game overides

		protected override void Initialize()
		{
			base.Initialize();

			// prep the default Graphics system
			GraphicsDevice = base.GraphicsDevice;
			var font = Content.Load<BitmapFont>("nez://Nez.Content.NezDefaultBMFont.xnb");
			Graphics.Instance = new Graphics(font);
		}

		protected override void Update(GameTime gameTime)
		{
			if (PauseOnFocusLost && !IsActive)
			{
				SuppressDraw();
				return;
			}

			var wallDt = (float)gameTime.ElapsedGameTime.TotalSeconds;

			if (!UseFixedTimeStep)
			{
				// legacy variable-step path: one simulation update per rendered frame with the real frame delta
				Time.Update(wallDt);
				Input.Update();

				if (ExitOnEscapeKeypress &&
					(Input.IsKeyDown(Keys.Escape) || Input.GamePads[0].IsButtonReleased(Buttons.Back)))
				{
					base.Exit();
					return;
				}

				if (_scene != null)
				{
					UpdateGlobalManagers();
					UpdateSceneIfAllowed();
					HandleSceneSwap();
				}
			}
			else
			{
				// fixed-step path: input is polled exactly once per rendered frame so edge-triggered input
				// (pressed/released) fires once no matter how many simulation steps run this frame
				Input.Update();

#if DEBUG
				// a frozen frame advances nothing: no steps, no presentation pass, no scene swap, no console
				if (DebugFrameOverlay != null && DebugFrameOverlay.Update())
				{
#if FNA
					FrameworkDispatcher.Update();
#endif
					return;
				}
#endif

				if (ExitOnEscapeKeypress &&
					(Input.IsKeyDown(Keys.Escape) || Input.GamePads[0].IsButtonReleased(Buttons.Back)))
				{
					base.Exit();
					return;
				}

				if (wallDt > Time.MaxDeltaTime)
					wallDt = Time.MaxDeltaTime;

				var speed = SimulationSuspended ? 0f : SimulationSpeed;
				var steps = FixedStepScheduler.ComputeSteps(ref _fixedStepAccumulator, wallDt, speed, FixedStepSeconds, MaxStepsPerFrame);

				if (_scene != null)
				{
					for (var i = 0; i < steps; i++)
						RunSimulationStep();

					if (PendingExtraSteps > 0)
					{
						// always make progress: at least one extra step per frame, then as many as the wall budget allows
						_extraStepStopwatch.Restart();
						do
						{
							PendingExtraSteps--;
							RunSimulationStep();
						} while (PendingExtraSteps > 0 && _extraStepStopwatch.Elapsed.TotalSeconds < ExtraStepWallBudgetSeconds);

						// throttle: with more steps still pending, give the core a rest proportional to the burst so
						// the seek holds its duty cycle (the frame just takes longer; the last burst never rests)
						if (PendingExtraSteps > 0 && ExtraStepDutyCycle < 1f)
						{
							var rest = FixedStepScheduler.ComputeRestSeconds((float)_extraStepStopwatch.Elapsed.TotalSeconds, ExtraStepDutyCycle);
							var restMs = (int)(rest * 1000f + 0.5f);
							if (restMs > 0)
								System.Threading.Thread.Sleep(restMs);
						}
					}

					// presentation pass: UI, camera and other per-frame code see the real frame delta
					IsInSimulationStep = false;
					Time.PresentationUpdate(wallDt);
					if (IsSceneUpdateAllowed())
						_scene.PresentationUpdate();

					// a UI interaction may have requested a new Scene
					HandleSceneSwap();
				}
				else
				{
					Time.PresentationUpdate(wallDt);
				}
			}

			EndDebugUpdate();

#if FNA
			// MonoGame only updates old-school XNA Components in Update which we dont care about. FNA's core FrameworkDispatcher needs
			// Update called though so we do so here.
			FrameworkDispatcher.Update();
#endif
		}

		/// <summary>
		/// runs one fixed simulation step: clock, global managers (coroutines, tweens, timers), Scene.Update and any
		/// pending Scene swap so the next step already ticks the new Scene
		/// </summary>
		void RunSimulationStep()
		{
			IsInSimulationStep = true;
			Time.SimulationStepUpdate(FixedStepSeconds);
			UpdateGlobalManagers();
			UpdateSceneIfAllowed();
			HandleSceneSwap();
			SimulationStepCount++;
		}

		void UpdateGlobalManagers()
		{
			for (var i = _globalManagers.Length - 1; i >= 0; i--)
			{
				if (_globalManagers.Buffer[i].Enabled)
					_globalManagers.Buffer[i].Update();
			}
		}

		/// <summary>
		/// read carefully:
		/// - we do not update the Scene while a SceneTransition is happening
		/// 	- unless it is SceneTransition that doesn't change Scenes (no reason not to update)
		///		- or it is a SceneTransition that has already switched to the new Scene (the new Scene needs to do its thing)
		/// </summary>
		bool IsSceneUpdateAllowed()
		{
			return _sceneTransition == null ||
				   (_sceneTransition != null &&
					(!_sceneTransition._loadsNewScene || _sceneTransition._isNewSceneLoaded));
		}

		void UpdateSceneIfAllowed()
		{
			if (IsSceneUpdateAllowed())
				_scene.Update();
		}

		void HandleSceneSwap()
		{
			if (_nextScene == null)
				return;

			_scene.End();

			_scene = _nextScene;
			_nextScene = null;
			OnSceneChanged();

			_scene.Begin();
		}

		protected override void Draw(GameTime gameTime)
		{
			if (PauseOnFocusLost && !IsActive)
				return;

			StartDebugDraw(gameTime.ElapsedGameTime);

			if (_sceneTransition != null)
				_sceneTransition.PreRender(Graphics.Instance.Batcher);

			// special handling of SceneTransition if we have one. We either render the SceneTransition or the Scene
			if (_sceneTransition != null)
			{
				if (_scene != null && _sceneTransition.WantsPreviousSceneRender &&
					!_sceneTransition.HasPreviousSceneRender)
				{
					_scene.Render();
					_scene.PostRender(_sceneTransition.PreviousSceneRender);
					StartCoroutine(_sceneTransition.OnBeginTransition());
				}
				else if (_scene != null && _sceneTransition._isNewSceneLoaded)
				{
					_scene.Render();
					_scene.PostRender();
				}

				_sceneTransition.Render(Graphics.Instance.Batcher);
			}
			else if (_scene != null)
			{
				_scene.Render();

#if DEBUG
				if (DebugRenderEnabled)
					Debug.Render();
#endif

				// render as usual if we dont have an active SceneTransition
				_scene.PostRender();
			}

			EndDebugDraw();
		}

#if !MONOGAME_38
		protected override void OnExiting(object sender, EventArgs args)
		{
			base.OnExiting(sender, args);
			Emitter.Emit(CoreEvents.Exiting);
		}
#else
		protected override void OnExiting(object sender, ExitingEventArgs args)
		{
			base.OnExiting(sender, args);
			Emitter.Emit(CoreEvents.Exiting);
		}

#endif

		#endregion

		#region Debug Injection

		[Conditional("DEBUG")]
		void EndDebugUpdate()
		{
#if DEBUG
			DebugConsole.Instance.Update();
			drawCalls = 0;
#endif
		}

		[Conditional("DEBUG")]
		void StartDebugDraw(TimeSpan elapsedGameTime)
		{
#if DEBUG
			// fps counter
			_frameCounter++;
			_frameCounterElapsedTime += elapsedGameTime;
			if (_frameCounterElapsedTime >= TimeSpan.FromSeconds(1))
			{
				var totalMemory = (GC.GetTotalMemory(false) / 1048576f).ToString("F");
				Window.Title = string.Format("{0} {1} fps - {2} MB", _windowTitle, _frameCounter, totalMemory);
				_frameCounter = 0;
				_frameCounterElapsedTime -= TimeSpan.FromSeconds(1);
			}
#endif
		}

		[Conditional("DEBUG")]
		void EndDebugDraw()
		{
#if DEBUG
			DebugFrameOverlay?.Render();
			DebugConsole.Instance.Render();
#if !FNA
			drawCalls = GraphicsDevice.Metrics.DrawCount;
#endif
#endif
		}

		#endregion

		/// <summary>
		/// Called after a Scene ends, before the next Scene begins
		/// </summary>
		void OnSceneChanged()
		{
			Emitter.Emit(CoreEvents.SceneChanged);
			Time.SceneChanged();
			GC.Collect();
		}

		/// <summary>
		/// temporarily runs SceneTransition allowing one Scene to transition to another smoothly with custom effects.
		/// </summary>
		/// <param name="sceneTransition">Scene transition.</param>
		public static T StartSceneTransition<T>(T sceneTransition) where T : SceneTransition
		{
			Insist.IsNull(_instance._sceneTransition,
				"You cannot start a new SceneTransition until the previous one has completed");
			_instance._sceneTransition = sceneTransition;
			return sceneTransition;
		}


		#region Global Managers

		/// <summary>
		/// adds a global manager object that will have its update method called each frame before Scene.update is called
		/// </summary>
		/// <returns>The global manager.</returns>
		/// <param name="manager">Manager.</param>
		public static void RegisterGlobalManager(GlobalManager manager)
		{
			_instance._globalManagers.Add(manager);
			manager.Enabled = true;
		}

		/// <summary>
		/// removes the global manager object
		/// </summary>
		/// <returns>The global manager.</returns>
		/// <param name="manager">Manager.</param>
		public static void UnregisterGlobalManager(GlobalManager manager)
		{
			_instance._globalManagers.Remove(manager);
			manager.Enabled = false;
		}

		/// <summary>
		/// gets the global manager of type T
		/// </summary>
		/// <returns>The global manager.</returns>
		/// <typeparam name="T">The 1st type parameter.</typeparam>
		public static T GetGlobalManager<T>() where T : GlobalManager
		{
			for (var i = 0; i < _instance._globalManagers.Length; i++)
			{
				if (_instance._globalManagers.Buffer[i] is T)
					return _instance._globalManagers.Buffer[i] as T;
			}

			return null;
		}

		#endregion


		#region Systems access

		/// <summary>
		/// starts a coroutine. Coroutines can yeild ints/floats to delay for seconds or yeild to other calls to startCoroutine.
		/// Yielding null will make the coroutine get ticked the next frame.
		/// </summary>
		/// <returns>The coroutine.</returns>
		/// <param name="enumerator">Enumerator.</param>
		public static ICoroutine StartCoroutine(IEnumerator enumerator)
		{
			return _instance._coroutineManager.StartCoroutine(enumerator);
		}

		/// <summary>
		/// schedules a one-time or repeating timer that will call the passed in Action
		/// </summary>
		/// <param name="timeInSeconds">Time in seconds.</param>
		/// <param name="repeats">If set to <c>true</c> repeats.</param>
		/// <param name="context">Context.</param>
		/// <param name="onTime">On time.</param>
		public static ITimer Schedule(float timeInSeconds, bool repeats, object context, Action<ITimer> onTime)
		{
			return _instance._timerManager.Schedule(timeInSeconds, repeats, context, onTime);
		}

		/// <summary>
		/// schedules a one-time timer that will call the passed in Action after timeInSeconds
		/// </summary>
		/// <param name="timeInSeconds">Time in seconds.</param>
		/// <param name="context">Context.</param>
		/// <param name="onTime">On time.</param>
		public static ITimer Schedule(float timeInSeconds, object context, Action<ITimer> onTime)
		{
			return _instance._timerManager.Schedule(timeInSeconds, false, context, onTime);
		}

		/// <summary>
		/// schedules a one-time or repeating timer that will call the passed in Action
		/// </summary>
		/// <param name="timeInSeconds">Time in seconds.</param>
		/// <param name="repeats">If set to <c>true</c> repeats.</param>
		/// <param name="onTime">On time.</param>
		public static ITimer Schedule(float timeInSeconds, bool repeats, Action<ITimer> onTime)
		{
			return _instance._timerManager.Schedule(timeInSeconds, repeats, null, onTime);
		}

		/// <summary>
		/// schedules a one-time timer that will call the passed in Action after timeInSeconds
		/// </summary>
		/// <param name="timeInSeconds">Time in seconds.</param>
		/// <param name="onTime">On time.</param>
		public static ITimer Schedule(float timeInSeconds, Action<ITimer> onTime)
		{
			return _instance._timerManager.Schedule(timeInSeconds, false, null, onTime);
		}

		#endregion
	}
}
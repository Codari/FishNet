#if UNITY_EDITOR || DEVELOPMENT_BUILD
#define DEVELOPMENT
#endif
using FishNet.Connection;
using FishNet.Serializing;
using FishNet.Transporting;
using GameKit.Dependencies.Utilities;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using FishNet.Managing.Observing;
using FishNet.Managing.Predicting;
using FishNet.Managing.Statistic;
using FishNet.Object;
using Unity.Profiling;
using UnityEngine;
using SystemStopwatch = System.Diagnostics.Stopwatch;

namespace FishNet.Managing.Timing
{
    /// <summary>
    /// Provides data and actions for network time and tick based systems.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("FishNet/Manager/TimeManager")]
    public sealed partial class TimeManager : MonoBehaviour
    {
        #region Types.
        /// <summary>
        /// How networking timing is performed.
        /// </summary>
        private enum TimingType
        {
            /// <summary>
            /// Send and read data on tick.
            /// </summary>
            Tick = 0,
            /// <summary>
            /// Send and read data as soon as possible. This does not include built-in components, which will still run on tick.
            /// </summary>
            Variable = 1
        }

        /// <summary>
        /// When OnUpdate is performed.
        /// </summary>
        private enum UpdateOrder : byte
        {
            BeforeTick = 0,
            AfterTick = 1
        }
        #endregion

        #region Public.
        /// <summary>
        /// NetworkManager used with this.
        /// </summary>
        public NetworkManager NetworkManager { get; private set; }
        /// <summary>
        /// Called when the local clients ping is updated.
        /// </summary>
        public event Action<long> OnRoundTripTimeUpdated;
        /// <summary>
        /// Called right before a tick occurs, as well before data is read.
        /// </summary>
        public event Action OnPreTick;
        /// <summary>
        /// Called after PreTick and before OnPostTick, most similar to FixedUpdate. This is commonly where you run replicate or other network.
        /// </summary>
        public event Action OnTick;
        /// <summary>
        /// When using TimeManager for physics timing, this is called immediately before physics simulation will occur for the tick.
        /// While using Unity for physics timing, this is called during FixedUpdate.
        /// This may be useful if you wish to run physics differently for stacked scenes.
        /// </summary>
        public event Action<float> OnPrePhysicsSimulation;
        /// <summary>
        /// When using TimeManager for physics timing, this is called immediately after the physics simulation has occured for the tick.
        /// While using Unity for physics timing, this is called during Update, only if a physics frame.
        /// This may be useful if you wish to run physics differently for stacked scenes.
        /// </summary>
        public event Action<float> OnPostPhysicsSimulation;
        /// <summary>
        /// Called after a tick occurs; physics would have simulated if using PhysicsMode.TimeManager.
        /// </summary>
        public event Action OnPostTick;
        /// <summary>
        /// Called when MonoBehaviours call Update.
        /// </summary>
        public event Action OnUpdate;
        /// <summary>
        /// Called when MonoBehaviours call LateUpdate.
        /// </summary>
        public event Action OnLateUpdate;
        /// <summary>
        /// Called when MonoBehaviours call FixedUpdate.
        /// </summary>
        public event Action OnFixedUpdate;
        /// <summary>
        /// How many ticks must pass to update timing.
        /// </summary>
        internal uint TimingTickInterval => _tickRate;
        /// <summary>
        /// RoundTripTime in milliseconds. This value includes latency from the tick rate.
        /// </summary>
        public long RoundTripTime { get; private set; }
        /// <summary>
        /// Returns half value of RoundTripTime rounded to nearest whole.
        /// </summary>
        public long HalfRoundTripTime => (long)Math.Round((double)RoundTripTime / 2d);
        /// <summary>
        /// Fewest replicates the server held queued for this client after a tick, over the interval before its last timing update.
        /// This is the input delay the client's replicates stood at, in ticks, past what jitter used. 0 until a timing update arrives. Only set on clients which are not also the server.
        /// </summary>
        public byte ReplicateQueueFloor { get; private set; }

        /// <summary>
        /// True if multiple ticks had occured within the past specified time.
        /// </summary>
        internal bool HasMultipleTicksOccurred(float timeSinceMultipleTicks)
        {
            return Time.unscaledTime - _lastMultipleTicksTime < timeSinceMultipleTicks;
        }

        /// <summary>
        /// Tick on the last received packet, be it from server or client.
        /// </summary>
        public EstimatedTick LastPacketTick { get; internal set; } = new();
        /// <summary>
        /// Current approximate network tick as it is on server.
        /// When running as client only this is an approximation to what the server tick is.
        /// The value of this field may increase and decrease as timing adjusts.
        /// This value is reset upon disconnecting.
        /// Tick can be used to get the server time by using TicksToTime().
        /// Use LocalTick for values that only increase.
        /// </summary>
        public uint Tick { get; internal set; }
        /// <summary>
        /// A fixed deltaTime for TickRate.
        /// </summary>
        [HideInInspector]
        public double TickDelta { get; private set; }
        /// <summary>
        /// True if the TimeManager will or has ticked this frame.
        /// </summary>
        public bool FrameTicked { get; private set; }
        /// <summary>
        /// Seconds to move per-frame work by this frame, used in place of Time.deltaTime so movement covers the same distance every tick.
        /// This only works for movement done in the OnUpdate callback of this TimeManager, and follows its update order.
        /// </summary>
        /// <remarks>
        /// With the update order BeforeTick, the default, OnUpdate movement is read by the same frame's tick, and every tick covers exactly one tick of movement.
        /// With AfterTick, OnUpdate movement is only read at the next frame's tick, so whether the next frame ticks is predicted by assuming it lasts as long as this one.
        /// When that prediction misses, the difference moves into the following tick.
        /// MonoBehaviour Update is not tied to the update order and gains nothing over Time.deltaTime.
        /// No time is lost: time held back on one frame is made up on a later one, so movement speed is unchanged. A frame which runs several ticks moves for all of them before the first tick reads it.
        /// The value may be zero on a frame where movement has already reached the next tick. It is scaled by Time.timeScale, as Time.deltaTime is.
        /// </remarks>
        public float NormalizedDeltaTime { get; private set; }
        /// <summary>
        /// How long the local server has been connected.
        /// </summary>
        public float ServerUptime { get; private set; }
        /// <summary>
        /// How long the local client has been connected.
        /// </summary>
        public float ClientUptime { get; private set; }
        /// <summary>
        /// True while ticks are made from Time.deltaTime, which follows Time.captureDeltaTime and Time.timeScale, instead of Time.unscaledDeltaTime.
        /// Off by default; switched only from code, by SetUseScaledFrameTime.
        /// </summary>
        public bool UseScaledFrameTime => _useScaledFrameTime;
        #endregion

        #region Serialized.
        /// <summary>
        /// When to invoke OnUpdate and other Unity callbacks relayed by the TimeManager.
        /// </summary>
        [Tooltip("When to invoke OnUpdate and other Unity callbacks relayed by the TimeManager.")]
        [SerializeField]
        private UpdateOrder _updateOrder = UpdateOrder.BeforeTick;
        /// <summary>
        /// Timing for sending and receiving data.
        /// </summary>
        [Tooltip("Timing for sending and receiving data.")]
        [SerializeField]
        private TimingType _timingType = TimingType.Tick;
        /// <summary>
        /// While true clients may drop local ticks if their devices are unable to maintain the tick rate.
        /// This could result in a temporary desynchronization but will prevent the client falling further behind on ticks by repeatedly running the logic cycle multiple times per frame.
        /// </summary>
        [Tooltip("While true clients may drop local ticks if their devices are unable to maintain the tick rate. This could result in a temporary desynchronization but will prevent the client falling further behind on ticks by repeatedly running the logic cycle multiple times per frame.")]
        [SerializeField]
        private bool _allowTickDropping = true;
        /// <summary>
        /// Maximum number of ticks which may occur in a single frame before remainder are dropped for the frame.
        /// </summary>
        [Tooltip("Maximum number of ticks which may occur in a single frame before remainder are dropped for the frame.")]
        [Range(1, 25)]
        [SerializeField]
        private byte _maximumFrameTicks = 3;
        /// <summary>
        /// </summary>
        [Tooltip("How many times per second the server will simulate. This does not limit server frame rate.")]
        [Range(1, 240)]
        [SerializeField]
        private ushort _tickRate = 30;
        /// <summary>
        /// How many times per second the server will simulate. This does not limit server frame rate.
        /// </summary>
        public ushort TickRate
        {
            get => _tickRate;
            private set => _tickRate = value;
        }
        /// <summary>
        /// </summary>
        [Tooltip("How often in seconds to a connections ping. This is also responsible for approximating server tick. This value does not affect prediction.")]
        [Range(1, 15)]
        [SerializeField]
        private byte _pingInterval = 1;
        /// <summary>
        /// How often in seconds to a connections ping. This is also responsible for approximating server tick. This value does not affect prediction.
        /// </summary>
        public byte PingInterval => _pingInterval;
        /// <summary>
        /// </summary>
        [Tooltip("How to perform physics.")]
        [SerializeField]
        private PhysicsMode _physicsMode = PhysicsMode.Unity;
        /// <summary>
        /// How to perform physics.
        /// </summary>
        public PhysicsMode PhysicsMode => _physicsMode;
        #endregion

        #region Private.
        /// <summary>
        /// True to make ticks from Time.deltaTime rather than Time.unscaledDeltaTime. Not serialized, so no saved scene or prefab can switch it on.
        /// </summary>
        private bool _useScaledFrameTime;
        /// <summary>
        /// True once the fall-back to unscaled time while a remote client is certainly present has been logged, since scaled time was last switched on.
        /// A fall-back for a connection that may be the host's own client authenticating is not logged, so it does not spend this.
        /// </summary>
        private bool _scaledFrameTimeFallbackLogged;
        /// <summary>
        /// The server's connection for this process's own client, from that client's authentication until the next one or the server's stop.
        /// Kept here because the client forgets it (ClientManager.Connection goes back to empty) as soon as it stops,
        /// while the server holds it until the transport reports the disconnect: without it, that connection would count as remote while it leaves.
        /// </summary>
        private NetworkConnection _hostsOwnConnection;
        /// <summary>
        /// True while this process's client is starting or started at its transport, before and after its authentication.
        /// </summary>
        private bool _localClientConnecting;
        /// <summary>
        /// </summary>
        private uint _localTick;
        /// <summary>
        /// A tick that is not synchronized. This value will only increment. May be used for indexing or Ids with custom logic.
        /// When called on the server Tick is returned, otherwise LocalTick is returned.
        /// This value resets upon disconnecting.
        /// </summary>
        public uint LocalTick
        {
            get => NetworkManager.IsServerStarted ? Tick : _localTick;
            private set => _localTick = value;
        }
        /// <summary>
        /// Stopwatch used for pings.
        /// </summary>
        private SystemStopwatch _pingStopwatch = new();
        /// <summary>
        /// Ticks passed since last ping.
        /// </summary>
        private uint _pingTicks;
        /// <summary>
        /// MovingAverage instance used to calculate mean ping.
        /// </summary>
        private MovingAverage _pingAverage = new(5);
        /// <summary>
        /// Accumulating frame time to determine when to increase tick.
        /// </summary>
        private double _elapsedTickTime;
        /// <summary>
        /// Unscaled seconds movement using NormalizedDeltaTime is behind the time of the ticks run so far.
        /// </summary>
        private double _normalizedDeltaLag;
        /// <summary>
        /// Internal deltaTime for clients. Controlled by the server.
        /// </summary>
        private double _adjustedTickDelta;
        /// <summary>
        /// Fraction the client lengthens its tick by to drain its replicate queue on the server. Set by a timing update.
        /// </summary>
        private double _replicateQueuePace;
        /// <summary>
        /// Client ticks left to lengthen by _replicateQueuePace. Pacing ends with them, so a lost timing update cannot leave a client paced.
        /// </summary>
        private uint _replicateQueuePacedTicks;
        /// <summary>
        /// True if a client tick was paced since the last timing update. The ticks that tick fell behind the server are then the pacing's, not drift to correct.
        /// </summary>
        private bool _pacedSinceTimingUpdate;
        /// <summary>
        /// Server tick of the packet that carried the last timing update the pacing applied.
        /// </summary>
        private uint _lastReplicateQueueReportTick;
        /// <summary>
        /// Ticks of replicates this client has not sent because of pacing, over the session: the sum of the pace of every paced tick.
        /// </summary>
        private double _replicateQueuePaced;
        /// <summary>
        /// _replicateQueuePaced as each LocalTick began, indexed by LocalTick modulo its length, so a report can tell what it has not seen yet.
        /// </summary>
        private readonly double[] _replicateQueuePacedAt = new double[REPLICATE_QUEUE_PACED_HISTORY];
        /// <summary>
        /// Local ticks of pacing kept to subtract from a report: over 4 seconds at 60 Hz, past any round trip a client stays connected through.
        /// </summary>
        private const int REPLICATE_QUEUE_PACED_HISTORY = 256;
        /// <summary>
        /// Last frame an iteration occurred for incoming.
        /// </summary>
        private int _lastIncomingIterationFrame = -1;
        /// <summary>
        /// True if client received Pong since last ping.
        /// </summary>
        private bool _receivedPong = true;
        /// <summary>
        /// Last unscaledTime multiple ticks occurred in a single frame.
        /// </summary>
        private float _lastMultipleTicksTime;
        /// <summary>
        /// Number of TimeManagers open which are using manual physics.
        /// </summary>
        private static uint _manualPhysics;
        /// <summary>
        /// True if FixedUpdate called this frame and using Unity physics mode.
        /// </summary>
        private bool _fixedUpdateTimeStep;
        /// <summary>
        /// </summary>
        private float _physicsTimeScale = 1f;

        /// <summary>
        /// Gets the current physics time scale.
        /// </summary>
        /// <returns></returns>
        public float GetPhysicsTimeScale() => _physicsTimeScale;

        /// <summary>
        /// Sets the physics time scale.
        /// This is not automatically synchronized.
        /// </summary>
        /// <param name = "value">New value.</param>
        public void SetPhysicsTimeScale(float value)
        {
            value = Mathf.Clamp(value, 0f, float.PositiveInfinity);
            _physicsTimeScale = value;
        }

        /// <summary>
        /// Makes ticks from Time.deltaTime, which follows Time.captureDeltaTime and Time.timeScale, instead of Time.unscaledDeltaTime.
        /// With Time.captureDeltaTime set to TickDelta and the frame rate uncapped, a server runs exactly one tick a frame, as fast as its frames go: an offline simulation, not a real-time one.
        /// Only for a server with no remote client: a remote client's prediction and its replicate pacing are measured in real time.
        /// A host's own client is allowed, since it shares this manager's ticks: it neither predicts nor paces, and its ping counts ticks alone while this is on.
        /// It is still sent everything over the transport, so it is one tick behind the server only when the transport delivers within a frame's pass (an in-process one);
        /// over Tugboat each message waits real milliseconds for LiteNetLib's logic thread (UpdateTime, 15 ms), which at one tick a frame is as many ticks as there are frames in those milliseconds.
        /// Until the host's own client is authenticated it cannot be told from a remote one: the server holds its connection from the transport's connect,
        /// and the client learns which it is only from the server's Authenticated message. One such connection in that window counts as remote for ticks, unlogged:
        /// it may really be remote, and the host's own client cannot ping before it is authenticated while the server's client timeout counts ticks.
        /// Switching it on in that window is accepted, and its ticks come from scaled time from the frame the host's own client is authenticated.
        /// Switching it on is refused, and false returned, while a remote client is certainly present: a client is started without the server, the server has
        /// a client other than its own while its own is authenticated or none is starting, or two it cannot tell apart while its own authenticates.
        /// While it is on, a frame on which a client counts as remote makes its ticks from unscaled time, logged once if the client is certainly remote.
        /// Keep Time.timeScale at 1 while it is on: NormalizedDeltaTime scales by it again.
        /// Off by default, and never serialized, so it is on only where code switches it on.
        /// </summary>
        /// <param name = "value">True for scaled frame time, false for FishNet's default unscaled time.</param>
        /// <returns>True if the setting is now value.</returns>
        public bool SetUseScaledFrameTime(bool value)
        {
            if (value && GetRemoteClientsForFrameTime() == FrameTimeClients.Remote)
            {
                NetworkManager.LogWarning($"Scaled frame time cannot be used while a remote client is started or connected. Ticks stay on unscaled time.");
                return false;
            }

            _useScaledFrameTime = value;
            _scaledFrameTimeFallbackLogged = false;
            return true;
        }

        /// <summary>
        /// Which clients make a frame's ticks come from unscaled time.
        /// </summary>
        private enum FrameTimeClients : byte
        {
            /// <summary>
            /// None: no client, or only the host's own, known by its connection.
            /// </summary>
            None,
            /// <summary>
            /// One connection the server cannot tell from the host's own client, while that client is starting and not yet authenticated.
            /// </summary>
            MaybeHostsOwn,
            /// <summary>
            /// A remote client, certainly.
            /// </summary>
            Remote
        }

        /// <summary>
        /// Which clients make this frame's ticks come from unscaled time, whatever UseScaledFrameTime says.
        /// A client started without the local server is remote. On a server, a connection is the host's own once its client is authenticated
        /// (ClientManager.Connection, kept in _hostsOwnConnection while it leaves); before that, while the host's own client is starting,
        /// one other connection may be its own, since the server adds it at the transport's connect and the client is told which it is only
        /// by the server's Authenticated message, after the version check and the authenticator. Two cannot both be its own, so one of them is remote.
        /// </summary>
        private FrameTimeClients GetRemoteClientsForFrameTime()
        {
            if (NetworkManager == null)
                return FrameTimeClients.None;

            if (!NetworkManager.IsServerStarted)
                return NetworkManager.IsClientStarted ? FrameTimeClients.Remote : FrameTimeClients.None;

            int unknown = 0;
            foreach (NetworkConnection connection in NetworkManager.ServerManager.Clients.Values)
            {
                if (!connection.IsLocalClient && !ReferenceEquals(connection, _hostsOwnConnection))
                    unknown++;
            }

            if (unknown == 0)
                return FrameTimeClients.None;
            if (unknown == 1 && HostsOwnClientIsAuthenticating())
                return FrameTimeClients.MaybeHostsOwn;

            return FrameTimeClients.Remote;
        }

        /// <summary>
        /// True while this process's client is starting or started at its transport but has not been told its connection by the server.
        /// </summary>
        private bool HostsOwnClientIsAuthenticating()
        {
            if (!_localClientConnecting)
                return false;

            NetworkConnection connection = NetworkManager.ClientManager.Connection;
            return connection is null || !connection.IsAuthenticated;
        }

        /// <summary>
        /// True while this frame's ticks are made from scaled frame time: UseScaledFrameTime is on and no client counts as remote.
        /// </summary>
        private bool TicksFromScaledFrameTime() => _useScaledFrameTime && GetRemoteClientsForFrameTime() == FrameTimeClients.None;

        /// <summary>
        /// This frame's time for making ticks: Time.unscaledDeltaTime, or Time.deltaTime while UseScaledFrameTime is on and no client counts as remote.
        /// </summary>
        private double GetFrameDeltaTime()
        {
            if (!_useScaledFrameTime)
                return Time.unscaledDeltaTime;

            FrameTimeClients clients = GetRemoteClientsForFrameTime();
            if (clients != FrameTimeClients.None)
            {
                /* Only a client that is certainly remote is logged: the host's own client authenticating is expected, and logging it would spend
                 * the one warning a remote client arriving later needs. */
                if (clients == FrameTimeClients.Remote && !_scaledFrameTimeFallbackLogged)
                {
                    _scaledFrameTimeFallbackLogged = true;
                    NetworkManager.LogWarning($"A remote client is present while scaled frame time is on. Ticks are made from unscaled time while it is.");
                }
                return Time.unscaledDeltaTime;
            }

            /* Time.deltaTime is a float, so a frame captured at TickDelta reads as TickDelta rounded to a float, a little over it at 60 Hz.
             * Counted as exactly TickDelta, so the remainder never creeps up to an extra tick on one frame. */
            float delta = Time.deltaTime;
            return delta == (float)TickDelta ? TickDelta : delta;
        }

        /// <summary>
        /// </summary>
        private NetworkTrafficStatistics _networkTrafficStatistics;
        #endregion

        #region Private Profiler Markers
        private static readonly ProfilerMarker _pm_OnFixedUpdate = new("TimeManager.OnFixedUpdate()");
        private static readonly ProfilerMarker _pm_OnPostPhysicsSimulation = new("TimeManager.OnPostPhysicsSimulation(float)");
        private static readonly ProfilerMarker _pm_OnPrePhysicsSimulation = new("TimeManager.OnPrePhysicsSimulation(float)");
        private static readonly ProfilerMarker _pm_OnUpdate = new("TimeManager.OnUpdate()");
        private static readonly ProfilerMarker _pm_OnLateUpdate = new("TimeManager.OnLateUpdate(float)");
        private static readonly ProfilerMarker _pm_OnRoundTripTimeUpdated = new("TimeManager.OnRoundTripTimeUpdated(float)");
        private static readonly ProfilerMarker _pm_OnPreTick = new("TimeManager.OnPreTick()");
        private static readonly ProfilerMarker _pm_OnTick = new("TimeManager.OnTick()");
        private static readonly ProfilerMarker _pm_OnPostTick = new("TimeManager.OnPostTick()");
        private static readonly ProfilerMarker _pm_PhysicsSimulate = new("TimeManager.Physics.Simulate(float)");
        private static readonly ProfilerMarker _pm_Physics2DSimulate = new("TimeManager.Physics2D.Simulate(float)");
        #endregion

        #region Const.
        /// <summary>
        /// Value for a tick that is invalid.
        /// </summary>
        public const uint UNSET_TICK = 0;
        /// <summary>
        /// Playerprefs string to load and save user fixed time.
        /// </summary>
        private const string SAVED_FIXED_TIME_TEXT = "SavedFixedTimeFN";
        #endregion

        #if UNITY_EDITOR
        private void OnDisable()
        {
            // If closing/stopping.
            if (ApplicationState.IsQuitting())
            {
                _manualPhysics = 0;
                UnsetSimulationSettings();
            }
            else if (PhysicsMode == PhysicsMode.TimeManager)
            {
                _manualPhysics = Math.Max(0, _manualPhysics - 1);
            }
        }
        #endif

        /// <summary>
        /// Called when FixedUpdate ticks. This is called before any other script.
        /// </summary>
        internal void TickFixedUpdate()
        {
            using (_pm_OnFixedUpdate.Auto())
                OnFixedUpdate?.Invoke();

            /* Invoke onsimulation if using Unity time.
             * Otherwise let the tick cycling part invoke. */
            if (PhysicsMode == PhysicsMode.Unity)
            {
                /* If fixedUpdateTimeStep then that means
                 * FixedUpdate already called for this frame, which
                 * means a post physics should also be called.
                 * This can only happen if a FixedUpdate occurs
                 * multiple times per frame. */
                if (_fixedUpdateTimeStep)
                {
                    using (_pm_OnPostPhysicsSimulation.Auto())
                        OnPostPhysicsSimulation?.Invoke(Time.fixedDeltaTime);
                }

                _fixedUpdateTimeStep = true;

                using (_pm_OnPrePhysicsSimulation.Auto())
                    OnPrePhysicsSimulation?.Invoke(Time.fixedDeltaTime);
            }
        }

        /// <summary>
        /// Called when Update ticks. This is called before any other script.
        /// </summary>
        internal void TickUpdate()
        {
            if (NetworkManager.IsServerStarted)
                ServerUptime += Time.deltaTime;
            if (NetworkManager.IsClientStarted)
                ClientUptime += Time.deltaTime;

            //Set before OnUpdate so it is ready regardless of update order.
            UpdateNormalizedDeltaTime();

            bool beforeTick = _updateOrder == UpdateOrder.BeforeTick;
            if (beforeTick)
            {
                using (_pm_OnUpdate.Auto())
                    OnUpdate?.Invoke();

                MethodLogic();
            }
            else
            {
                MethodLogic();

                using (_pm_OnUpdate.Auto())
                    OnUpdate?.Invoke();
            }

            void MethodLogic()
            {
                IncreaseTick();
                /* Invoke onsimulation if using Unity time.
                 * Otherwise let the tick cycling part invoke. */
                if (PhysicsMode == PhysicsMode.Unity && _fixedUpdateTimeStep)
                {
                    _fixedUpdateTimeStep = false;

                    using (_pm_OnPostPhysicsSimulation.Auto())
                        OnPostPhysicsSimulation?.Invoke(Time.fixedDeltaTime);
                }
            }
        }

        /// <summary>
        /// Called when LateUpdate ticks. This is called after all other scripts.
        /// </summary>
        internal void TickLateUpdate()
        {
            using (_pm_OnLateUpdate.Auto())
                OnLateUpdate?.Invoke();
        }

        /// <summary>
        /// Initializes this script for use.
        /// </summary>
        internal void InitializeOnce_Internal(NetworkManager networkManager)
        {
            NetworkManager = networkManager;
            LastPacketTick.Initialize(networkManager.TimeManager);
            SetInitialValues();

            networkManager.StatisticsManager.TryGetNetworkTrafficStatistics(out _networkTrafficStatistics);
            networkManager.ServerManager.OnServerConnectionState += ServerManager_OnServerConnectionState;
            networkManager.ClientManager.OnClientConnectionState += ClientManager_OnClientConnectionState;
            networkManager.ClientManager.OnAuthenticated += ClientManager_OnAuthenticated;

            AddNetworkLoops();
        }

        /// <summary>
        /// Adds network loops to gameObject.
        /// </summary>
        private void AddNetworkLoops()
        {
            // Writer.
            if (!gameObject.TryGetComponent<NetworkWriterLoop>(out _))
                gameObject.AddComponent<NetworkWriterLoop>();
            // Reader.
            if (!gameObject.TryGetComponent<NetworkReaderLoop>(out _))
                gameObject.AddComponent<NetworkReaderLoop>();
        }

        /// <summary>
        /// Called after the local client connection state changes.
        /// </summary>
        private void ClientManager_OnClientConnectionState(ClientConnectionStateArgs obj)
        {
            _localClientConnecting = obj.ConnectionState == LocalConnectionState.Starting || obj.ConnectionState == LocalConnectionState.Started;

            if (obj.ConnectionState != LocalConnectionState.Started)
            {
                if (!NetworkManager.IsServerStarted)
                    LastPacketTick.ResetTicks();
                _pingStopwatch.Stop();
                ClientUptime = 0f;
                ResetReplicateQueuePacing();

                // Only reset ticks if also not server.
                if (!NetworkManager.IsServerStarted)
                {
                    LocalTick = 0;
                    Tick = 0;
                    SetTickRate(TickRate);
                }
            }
            // Started.
            else
            {
                _pingStopwatch.Restart();
            }
        }

        /// <summary>
        /// Called after the local server connection state changes.
        /// </summary>
        private void ServerManager_OnServerConnectionState(ServerConnectionStateArgs obj)
        {
            // If no servers are running.
            if (!NetworkManager.ServerManager.IsAnyServerStarted())
            {
                LastPacketTick.ResetTicks();
                ServerUptime = 0f;
                Tick = 0;
                _hostsOwnConnection = null;
            }
        }

        /// <summary>
        /// Remembers a host's own connection once its client is told which it is, so scaled frame time still knows it while it leaves.
        /// </summary>
        private void ClientManager_OnAuthenticated()
        {
            if (NetworkManager.IsServerStarted)
                _hostsOwnConnection = NetworkManager.ClientManager.Connection;
        }

        /// <summary>
        /// Sets values to use based on settings.
        /// </summary>
        private void SetInitialValues()
        {
            SetTickRate(TickRate);
            InitializePhysicsMode(PhysicsMode);
        }

        /// <summary>
        /// Sets simulation settings to Unity defaults.
        /// </summary>
        private void UnsetSimulationSettings()
        {
            SetAutomaticPhysicsSimulation(true);

            float simulationTime = PlayerPrefs.GetFloat(SAVED_FIXED_TIME_TEXT, float.MinValue);
            if (simulationTime != float.MinValue)
                Time.fixedDeltaTime = simulationTime;
        }

        /// <summary>
        /// Sets automatic physics simulation mode.
        /// </summary>
        /// <param name = "automatic"></param>
        private void SetAutomaticPhysicsSimulation(bool automatic)
        {
            #if UNITY_2022_1_OR_NEWER
            if (automatic)
            {
                Physics.simulationMode = SimulationMode.FixedUpdate;
                Physics2D.simulationMode = SimulationMode2D.FixedUpdate;
            }
            else
            {
                Physics.simulationMode = SimulationMode.Script;
                Physics2D.simulationMode = SimulationMode2D.Script;
            }
            #else
            Physics.autoSimulation = automatic;
            if (automatic)
                Physics2D.simulationMode = SimulationMode2D.FixedUpdate;
            else
                Physics2D.simulationMode = SimulationMode2D.Script;
            #endif
        }

        /// <summary>
        /// Initializes physics mode when starting.
        /// </summary>
        /// <param name = "automatic"></param>
        private void InitializePhysicsMode(PhysicsMode mode)
        {
            // Disable.
            if (mode == PhysicsMode.Disabled)
            {
                SetPhysicsMode(mode);
            }
            // Do not automatically simulate.
            else if (mode == PhysicsMode.TimeManager)
            {
                #if UNITY_EDITOR
                // Preserve user tick rate.
                PlayerPrefs.SetFloat(SAVED_FIXED_TIME_TEXT, Time.fixedDeltaTime);
                // Let the player know.
                // if (Time.fixedDeltaTime != (float)TickDelta)
                //    Debug.LogWarning("Time.fixedDeltaTime is being overriden with TimeManager.TickDelta");
                #endif
                Time.fixedDeltaTime = (float)TickDelta;
                /* Only check this if network manager
                 * is not null. It would be null via
                 * OnValidate. */
                if (NetworkManager != null)
                {
                    // If at least one time manager is already running manual physics.
                    if (_manualPhysics > 0)
                        NetworkManager.LogError($"There are multiple TimeManagers instantiated which are using manual physics. Manual physics with multiple TimeManagers is not supported.");

                    _manualPhysics++;
                }

                SetPhysicsMode(mode);
            }
            // Automatically simulate.
            else
            {
                #if UNITY_EDITOR
                float savedTime = PlayerPrefs.GetFloat(SAVED_FIXED_TIME_TEXT, float.MinValue);
                if (savedTime != float.MinValue && Time.fixedDeltaTime != savedTime)
                {
                    Debug.LogWarning("Time.fixedDeltaTime has been set back to user values.");
                    Time.fixedDeltaTime = savedTime;
                }

                PlayerPrefs.DeleteKey(SAVED_FIXED_TIME_TEXT);
                #endif
                SetPhysicsMode(mode);
            }
        }

        /// <summary>
        /// Updates physics based on which physics mode to use.
        /// </summary>
        /// <param name = "enabled"></param>
        public void SetPhysicsMode(PhysicsMode mode)
        {
            _physicsMode = mode;

            // Disable.
            if (mode == PhysicsMode.Disabled || mode == PhysicsMode.TimeManager)
                SetAutomaticPhysicsSimulation(false);
            // Automatically simulate.
            else
                SetAutomaticPhysicsSimulation(true);
        }

        #region PingPong.
        /// <summary>
        /// Modifies client ping based on LocalTick and clientTIck.
        /// </summary>
        /// <param name = "clientTick"></param>
        internal void ModifyPing(uint clientTick)
        {
            uint tickDifference = LocalTick - clientTick;
            _pingAverage.ComputeAverage(tickDifference);
            double averageInTime = _pingAverage.Average * TickDelta * 1000;
            RoundTripTime = (long)Math.Round(averageInTime);
            _receivedPong = true;

            using (_pm_OnRoundTripTimeUpdated.Auto())
                OnRoundTripTimeUpdated?.Invoke(RoundTripTime);
        }

        /// <summary>
        /// Sends a ping to the server.
        /// </summary>
        private void TrySendPing(uint? tickOverride = null)
        {
            byte pingInterval = PingInterval;

            /* How often client may send ping is based on if
             * the server responded to the last ping.
             * A response may not be received if the server
             * believes the client is pinging too fast, or if the
             * client is having difficulties reaching the server. */
            long requiredTime = pingInterval * 1000;
            float multiplier = _receivedPong ? 1f : 1.5f;

            requiredTime = (long)(requiredTime * multiplier);
            uint requiredTicks = TimeToTicks(pingInterval * multiplier);

            _pingTicks++;
            /* We cannot just consider time because ticks might run slower
             * from adjustments. We also cannot only consider ticks because
             * they might run faster from adjustments. Therefor require both
             * to have pass checks.
             * While ticks come from scaled frame time (a host's own client) they are the only clock,
             * so ticks alone decide: a ping every interval of ticks, as at real time, keeps the
             * connection's packet tick, which the server's timeout counts in ticks, as fresh as at real time. */
            if (_pingTicks < requiredTicks)
                return;
            if (_pingStopwatch.ElapsedMilliseconds < requiredTime && !TicksFromScaledFrameTime())
                return;

            _pingTicks = 0;
            _pingStopwatch.Restart();
            // Unset receivedPong, wait for new response.
            _receivedPong = false;

            uint tick = tickOverride == null ? LocalTick : tickOverride.Value;
            PooledWriter writer = WriterPool.Retrieve();
            writer.WritePacketIdUnpacked(PacketId.PingPong);
            writer.WriteTickUnpacked(tick);

            #if DEVELOPMENT && !UNITY_SERVER
            if (_networkTrafficStatistics != null)
                _networkTrafficStatistics.AddOutboundPacketIdData(PacketId.PingPong, string.Empty, writer.Length, gameObject: null, asServer: false);
            #endif

            NetworkManager.TransportManager.SendToServer((byte)Channel.Unreliable, writer.GetArraySegment());
            writer.Store();
        }

        /// <summary>
        /// Sends a pong to a client.
        /// </summary>
        internal void SendPong(NetworkConnection conn, uint clientTick)
        {
            if (!conn.IsActive || !conn.IsAuthenticated)
                return;

            PooledWriter writer = WriterPool.Retrieve();
            writer.WritePacketIdUnpacked(PacketId.PingPong);
            writer.WriteTickUnpacked(clientTick);

            #if DEVELOPMENT && !UNITY_SERVER
            if (_networkTrafficStatistics != null)
                _networkTrafficStatistics.AddOutboundPacketIdData(PacketId.PingPong, string.Empty, writer.Length, gameObject: null, asServer: true);
            #endif

            conn.SendToClient((byte)Channel.Unreliable, writer.GetArraySegment());
            writer.Store();
        }
        #endregion

        /// <summary>
        /// Sets NormalizedDeltaTime for this frame, working out this frame's ticks with the same test IncreaseTick uses.
        /// </summary>
        private void UpdateNormalizedDeltaTime()
        {
            double timePerSimulation = NetworkManager.IsServerStarted ? TickDelta : PacedTickDelta;
            double frameDelta = GetFrameDeltaTime();
            if (timePerSimulation <= 0d)
            {
                NormalizedDeltaTime = (float)frameDelta * Time.timeScale;
                return;
            }

            //Ticks this frame will run, and the time left over after them.
            double elapsed = _elapsedTickTime + frameDelta;
            int ticks = (int)Math.Floor(elapsed / timePerSimulation);
            if (_allowTickDropping && ticks > _maximumFrameTicks)
            {
                ticks = _maximumFrameTicks;
                elapsed = timePerSimulation * _maximumFrameTicks;
            }

            _normalizedDeltaLag += ticks * timePerSimulation;
            double untilNextTick = _normalizedDeltaLag + timePerSimulation;
            double delta;
            /* Before tick: movement this frame is read by this frame's ticks, so a ticking frame reaches
             * the time of its last tick exactly, and other frames never pass the next tick's time. */
            if (_updateOrder == UpdateOrder.BeforeTick)
            {
                delta = ticks > 0 ? _normalizedDeltaLag : Math.Min(frameDelta, untilNextTick);
            }
            /* After tick: movement this frame is read at the next frame's tick, so it reaches that tick's
             * time exactly when the next frame ticks, and never passes it otherwise. Whether the next
             * frame ticks is unknown, so it is assumed to last as long as this one. */
            else
            {
                double remainder = elapsed - ticks * timePerSimulation;
                bool nextFrameTicks = remainder + frameDelta >= timePerSimulation;
                delta = nextFrameTicks ? untilNextTick : Math.Min(frameDelta, untilNextTick);
            }
            if (delta < 0d)
                delta = 0d;
            _normalizedDeltaLag -= delta;

            NormalizedDeltaTime = (float)(delta * Time.timeScale);
        }

        /// <summary>
        /// Increases the tick based on simulation rate.
        /// </summary>
        private void IncreaseTick()
        {
            bool isClient = NetworkManager.IsClientStarted;
            bool isServer = NetworkManager.IsServerStarted;

            double timePerSimulation = isServer ? TickDelta : PacedTickDelta;
            if (timePerSimulation == 0d)
            {
                NetworkManager.LogWarning($"Simulation delta cannot be 0. Network timing will not continue.");
                return;
            }

            double time = GetFrameDeltaTime();

            _elapsedTickTime += time;
            FrameTicked = _elapsedTickTime >= timePerSimulation;

            // Number of ticks to occur this frame.
            int ticksCount = Mathf.FloorToInt((float)(_elapsedTickTime / timePerSimulation));
            if (ticksCount > 1)
                _lastMultipleTicksTime = Time.unscaledTime;

            if (_allowTickDropping)
            {
                // If ticks require dropping. Set exactly to maximum ticks.
                if (ticksCount > _maximumFrameTicks)
                    _elapsedTickTime = timePerSimulation * (double)_maximumFrameTicks;
            }

            bool variableTiming = _timingType == TimingType.Variable;
            bool frameTicked = FrameTicked;
            float tickDelta = (float)TickDelta * GetPhysicsTimeScale();

            do
            {
                if (frameTicked)
                {
                    using (_pm_OnPreTick.Auto())
                        OnPreTick?.Invoke();
                }

                /* This has to be called inside the loop because
                 * OnPreTick promises data hasn't been read yet.
                 * Therefor iterate must occur after OnPreTick.
                 * Iteration will only run once per frame. */
                if (frameTicked || variableTiming)
                    TryIterateData(true);

                if (frameTicked)
                {
                    // Tell predicted objecs to reconcile before OnTick.
                    NetworkManager.PredictionManager.ReconcileToStates();

                    using (_pm_OnTick.Auto())
                        OnTick?.Invoke();

                    if (PhysicsMode == PhysicsMode.TimeManager && tickDelta > 0f)
                    {
                        InvokeOnPhysicsSimulation(preSimulation: true, tickDelta);
                        SimulatePhysics(tickDelta);
                        InvokeOnPhysicsSimulation(preSimulation: false, tickDelta);
                    }

                    using (_pm_OnPostTick.Auto())
                        OnPostTick?.Invoke();
                    // After post tick send states.
                    NetworkManager.PredictionManager.SendStateUpdate();

                    /* If isClient this is the
                     * last tick during this loop. */
                    bool lastTick = _elapsedTickTime < timePerSimulation * 2d;
                    if (isClient && lastTick)
                        TrySendPing(LocalTick + 1);
                    if (NetworkManager.IsServerStarted)
                        SendTimingAdjustment();
                }

                // Send out data.
                if (frameTicked || variableTiming)
                    TryIterateData(false);

                if (frameTicked)
                {
                    _elapsedTickTime -= timePerSimulation;
                    Tick++;
                    LocalTick++;
                    
                    //Cache localTick to ObserverManager for performance.
                    NetworkManager.ObserverManager.LocalTick = LocalTick;

                    CountPacedTick();
                }
            } while (_elapsedTickTime >= timePerSimulation);
        }

        /// <summary>
        /// Client tick delta: the one timing updates align, lengthened while the server holds a standing queue of this client's replicates.
        /// </summary>
        private double PacedTickDelta => _adjustedTickDelta * (1d + _replicateQueuePace);

        /// <summary>
        /// True while this client lengthens its ticks to drain its replicate queue on the server.
        /// </summary>
        internal bool IsPacingReplicateQueue => _replicateQueuePacedTicks > 0;

        /// <summary>
        /// Counts a tick against the pacing a timing update asked for, ending the pacing with its last tick.
        /// </summary>
        private void CountPacedTick()
        {
            _replicateQueuePaced += _replicateQueuePace;
            // The client's own tick: pacing is a client's, and LocalTick is the server's Tick on a client host.
            _replicateQueuePacedAt[_localTick % REPLICATE_QUEUE_PACED_HISTORY] = _replicateQueuePaced;
            if (_replicateQueuePacedTicks == 0)
                return;

            _pacedSinceTimingUpdate = true;
            _replicateQueuePacedTicks--;
            if (_replicateQueuePacedTicks == 0)
                _replicateQueuePace = 0d;
        }

        /// <summary>
        /// Paces the client's next timing interval of ticks to drain what the server holds queued of its replicates past the target.
        /// </summary>
        /// <param name = "queueFloor">Fewest replicates the server held queued for this client after a tick, over the last timing interval.</param>
        /// <param name = "sentThrough">The last of this client's ticks the server had replicates of when it took the floor: the tick the report echoes.</param>
        private void PaceReplicateQueue(byte queueFloor, uint sentThrough)
        {
            ReplicateQueueFloor = queueFloor;
            /* The floor holds only the pacing that had reached the server. What this client
             * paced after the tick the report echoes, a round trip of it, is still on its way
             * and drains the queue too, so it is not asked for again. */
            double inFlight = PacedSince(sentThrough);
            _replicateQueuePace = NetworkManager.PredictionManager.GetReplicateQueuePace(queueFloor, TimingTickInterval, inFlight);
            _replicateQueuePacedTicks = _replicateQueuePace > 0d ? TimingTickInterval : 0;
        }

        /// <summary>
        /// Ticks of replicates this client has not sent because of pacing since its tick sentThrough: the pacing a report taken then cannot show.
        /// </summary>
        private double PacedSince(uint sentThrough)
        {
            uint after = sentThrough + 1;
            uint localTick = _localTick;
            if (after >= localTick)
                return 0d;

            uint back = Math.Min(localTick - after, REPLICATE_QUEUE_PACED_HISTORY - 1);
            return _replicateQueuePaced - _replicateQueuePacedAt[(localTick - back) % REPLICATE_QUEUE_PACED_HISTORY];
        }

        /// <summary>
        /// Stops pacing and forgets the server's last report of the queue and the pacing kept for the next one.
        /// </summary>
        private void ResetReplicateQueuePacing()
        {
            ReplicateQueueFloor = 0;
            _replicateQueuePace = 0d;
            _replicateQueuePacedTicks = 0;
            _pacedSinceTimingUpdate = false;
            _lastReplicateQueueReportTick = UNSET_TICK;
            _replicateQueuePaced = 0d;
            Array.Clear(_replicateQueuePacedAt, 0, _replicateQueuePacedAt.Length);
        }

        #region Tick conversions.
        /// <summary>
        /// Returns the percentage of how far the TimeManager is into the next tick as a double.
        /// Value will return between 0d and 1d.
        /// </summary>
        /// <returns></returns>
        public double GetTickPercentAsDouble()
        {
            if (NetworkManager == null)
                return 0d;

            return TickPercent;
        }

        /// <summary>
        /// How far into its next tick this clock is, 0 to 1. While a client paces its tick runs to TickDelta lengthened by the pace,
        /// so it divides by that, or the last part of every paced tick would read past 1. Not by PacedTickDelta: unpaced, and always
        /// on the server, this is upstream's _elapsedTickTime / TickDelta exactly, the adjusted delta's own percent left as it was.
        /// </summary>
        private double TickPercent => _elapsedTickTime / (TickDelta * (1d + _replicateQueuePace));

        /// <summary>
        /// Returns the current elapsed amount for the next tick.
        /// </summary>
        /// <returns></returns>
        public double GetTickElapsedAsDouble() => _elapsedTickTime;

        /// <summary>
        /// Returns the percentage of how far the TimeManager is into the next tick.
        /// Value will return between 0 and 100.
        /// </summary>
        public byte GetTickPercentAsByte()
        {
            double result = GetTickPercentAsDouble();
            return (byte)(result * 100d);
        }

        /// <summary>
        /// Converts a 0 to 100 byte value to a 0d to 1d percent value.
        /// This does not check for excessive byte values, such as anything over 100.
        /// </summary>
        public static double GetTickPercentAsDouble(byte value)
        {
            return value / 100d;
        }

        /// <summary>
        /// Returns a PreciseTick.
        /// </summary>
        /// <param name = "tick">Tick to set within the returned PreciseTick.</param>
        /// <returns></returns>
        public PreciseTick GetPreciseTick(uint tick)
        {
            if (NetworkManager == null)
                return default;

            double delta = NetworkManager.IsServerStarted ? TickDelta : PacedTickDelta;
            double percent = _elapsedTickTime / delta;

            return new(tick, percent);
        }

        /// <summary>
        /// Returns a PreciseTick.
        /// </summary>
        /// <param name = "tickType">Tick to use within PreciseTick.</param>
        /// <returns></returns>
        public PreciseTick GetPreciseTick(TickType tickType)
        {
            if (NetworkManager == null)
                return default;

            if (tickType == TickType.Tick)
            {
                return GetPreciseTick(Tick);
            }
            else if (tickType == TickType.LocalTick)
            {
                return GetPreciseTick(LocalTick);
            }
            else if (tickType == TickType.LastPacketTick)
            {
                return GetPreciseTick(LastPacketTick.LastRemoteTick);
            }
            else
            {
                NetworkManager.LogError($"TickType {tickType.ToString()} is unhandled.");
                return default;
            }
        }

        /// <summary>
        /// Converts current ticks to time.
        /// </summary>
        /// <param name = "tickType">TickType to compare against.</param>
        /// <returns></returns>
        public double TicksToTime(TickType tickType = TickType.LocalTick)
        {
            if (tickType == TickType.LocalTick)
            {
                return TicksToTime(LocalTick);
            }
            else if (tickType == TickType.Tick)
            {
                return TicksToTime(Tick);
            }
            else if (tickType == TickType.LastPacketTick)
            {
                return TicksToTime(LastPacketTick.LastRemoteTick);
            }
            else
            {
                NetworkManager.LogError($"TickType {tickType} is unhandled.");
                return 0d;
            }
        }

        /// <summary>
        /// Converts a PreciseTick to time.
        /// </summary>
        /// <param name = "pt">PreciseTick to convert.</param>
        /// <returns></returns>
        public double TicksToTime(PreciseTick pt)
        {
            double tickTime = TicksToTime(pt.Tick);
            double percentTime = pt.PercentAsDouble * TickDelta;
            return tickTime + percentTime;
        }

        /// <summary>
        /// Converts a number ticks to time.
        /// </summary>
        /// <param name = "ticks">Ticks to convert.</param>
        /// <returns></returns>
        public double TicksToTime(uint ticks)
        {
            return TickDelta * (double)ticks;
        }

        /// <summary>
        /// Gets time passed from currentTick to previousTick.
        /// </summary>
        /// <param name = "currentTick">The current tick.</param>
        /// <param name = "previousTick">The previous tick.</param>
        /// <returns></returns>
        public double TimePassed(uint currentTick, uint previousTick)
        {
            double multiplier;
            double result;
            if (currentTick >= previousTick)
            {
                multiplier = 1f;
                result = TicksToTime(currentTick - previousTick);
            }
            else
            {
                multiplier = -1f;
                result = TicksToTime(previousTick - currentTick);
            }

            return result * multiplier;
        }

        /// <summary>
        /// Gets time passed from Tick to preciseTick.
        /// </summary>
        /// <param name = "preciseTick">PreciseTick value to compare against.</param>
        /// <param name = "allowNegative">True to allow negative values. When false and value would be negative 0 is returned.</param>
        /// <returns></returns>
        public double TimePassed(PreciseTick preciseTick, bool allowNegative = false)
        {
            PreciseTick currentPt = GetPreciseTick(TickType.Tick);

            long tickDifference = (long)currentPt.Tick - (long)preciseTick.Tick;
            double percentDifference = currentPt.PercentAsDouble - preciseTick.PercentAsDouble;

            /* If tickDifference is less than 0 or tickDifference and percentDifference are 0 or less
             * then the result would be negative. */
            bool negativeValue = tickDifference < 0 || (tickDifference <= 0 && percentDifference <= 0);

            if (!allowNegative && negativeValue)
                return 0d;

            double tickTime = TimePassed(preciseTick.Tick, true);
            double percentTime = percentDifference * TickDelta;

            return tickTime + percentTime;
        }

        /// <summary>
        /// Gets time passed from Tick to previousTick.
        /// </summary>
        /// <param name = "previousTick">The previous tick.</param>
        /// <param name = "allowNegative">True to allow negative values. When false and value would be negative 0 is returned.</param>
        /// <returns></returns>
        public double TimePassed(uint previousTick, bool allowNegative = false)
        {
            uint currentTick = Tick;
            // Difference will be positive.
            if (currentTick >= previousTick)
            {
                return TicksToTime(currentTick - previousTick);
            }
            // Difference would be negative.
            else
            {
                if (!allowNegative)
                {
                    return 0d;
                }
                else
                {
                    double difference = TicksToTime(previousTick - currentTick);
                    return difference * -1d;
                }
            }
        }

        /// <summary>
        /// Converts time to ticks.
        /// </summary>
        /// <param name = "time">Time to convert as decimal.</param>
        /// <returns></returns>
        public uint TimeToTicks(double time, TickRounding rounding = TickRounding.RoundNearest)
        {
            double result = time / TickDelta;

            if (rounding == TickRounding.RoundNearest)
                return (uint)Math.Round(result);
            else if (rounding == TickRounding.RoundDown)
                return (uint)Math.Floor(result);
            else
                return (uint)Math.Ceiling(result);
        }

        /// <summary>
        /// Converts time to ticks.
        /// </summary>
        /// <param name = "time">Time to convert as whole (milliseconds)</param>
        /// <returns></returns>
        public uint TimeToTicks(long time, TickRounding rounding = TickRounding.RoundNearest)
        {
            double dTime = (double)time / 1000d;
            return TimeToTicks(dTime, rounding);
        }

        /// <summary>
        /// Converts time to a PreciseTick.
        /// </summary>
        /// <param name = "time">Time to convert.</param>
        /// <returns></returns>
        public PreciseTick TimeToPreciseTick(double time) => time.AsPreciseTick(TickDelta);

        /// <summary>
        /// Estimatedly converts a synchronized tick to what it would be for the local tick.
        /// </summary>
        /// <param name = "tick">Synchronized tick to convert.</param>
        /// <returns></returns>
        public uint TickToLocalTick(uint tick)
        {
            // Server will always have local and tick aligned.
            if (NetworkManager.IsServerStarted)
                return tick;

            long difference = Tick - tick;

            long result = LocalTick - difference;
            if (result <= 0)
                result = 0;

            return (uint)result;
        }

        /// <summary>
        /// Estimatedly converts a local tick to what it would be for the synchronized tick.
        /// </summary>
        /// <param name = "localTick">Local tick to convert.</param>
        /// <returns></returns>
        public uint LocalTickToTick(uint localTick)
        {
            // Server will always have local and tick aligned.
            if (NetworkManager.IsServerStarted)
                return localTick;

            long difference = LocalTick - localTick;

            long result = Tick - difference;
            if (result <= 0)
                result = 0;

            return (uint)result;
        }
        #endregion

        /// <summary>
        /// Invokes OnPreSimulation or OnPostSimulation.
        /// </summary>
        internal void InvokeOnPhysicsSimulation(bool preSimulation, float delta)
        {
            if (preSimulation)
            {
                using (_pm_OnPrePhysicsSimulation.Auto())
                    OnPrePhysicsSimulation?.Invoke(delta);
            }
            else
            {
                using (_pm_OnPostPhysicsSimulation.Auto())
                    OnPostPhysicsSimulation?.Invoke(delta);
            }
        }

        internal void SimulatePhysics(float delta)
        {
            using (_pm_PhysicsSimulate.Auto())
                Physics.Simulate(delta);
            using (_pm_Physics2DSimulate.Auto())
                Physics2D.Simulate(delta);
        }

        /// <summary>
        /// Tries to iterate incoming or outgoing data.
        /// </summary>
        /// <param name = "incoming">True to iterate incoming.</param>
        private void TryIterateData(bool incoming)
        {
            if (incoming)
            {
                /* It's not possible for data to come in
                 * more than once per frame but there could
                 * be new data going out each tick, since
                 * movement is often based off the tick system.
                 * Because of this don't iterate incoming if
                 * it's the same frame, but the outgoing
                 * may iterate multiple times per frame due to
                 * there possibly being multiple ticks per frame. */
                int frameCount = Time.frameCount;
                if (frameCount == _lastIncomingIterationFrame)
                    return;
                _lastIncomingIterationFrame = frameCount;

                NetworkManager.TransportManager.IterateIncoming(asServer: true);
                NetworkManager.TransportManager.IterateIncoming(asServer: false);
            }
            else
            {
                NetworkManager.TransportManager.IterateOutgoing(asServer: true);
                NetworkManager.TransportManager.IterateOutgoing(asServer: false);
            }
        }

        #region Timing adjusting.
        /// <summary>
        /// Changes the adjustedTickDelta, increasing or decreasing it.
        /// </summary>
        /// <param name = "additionalMultiplier">Amount to multiply expected change by. This can be used to make larger or smaller changes.</param>
        internal void ChangeAdjustedTickDelta(bool speedUp, double additionalMultiplier = 1d)
        {
            double share = TickDelta * 0.01d * additionalMultiplier;
            if (speedUp)
                _adjustedTickDelta -= share;
            else
                _adjustedTickDelta += share;
        }

        /// <summary>
        /// Sends a TimingUpdate packet to clients.
        /// </summary>
        private void SendTimingAdjustment()
        {
            // Send every second.
            if (LocalTick % TimingTickInterval == 0)
            {
                PooledWriter writer = WriterPool.Retrieve();

                foreach (NetworkConnection item in NetworkManager.ServerManager.Clients.Values)
                {
                    if (!item.IsAuthenticated)
                        continue;

                    writer.WritePacketIdUnpacked(PacketId.TimingUpdate);
                    writer.WriteTickUnpacked(item.PacketTick.Value());
                    writer.WriteUInt8Unpacked(item.TakeReplicateQueueFloor());
                    item.SendToClient((byte)Channel.Unreliable, writer.GetArraySegment());
                    writer.Clear();
                }

                writer.Store();

                #if DEVELOPMENT && !UNITY_SERVER
                if (_networkTrafficStatistics != null)
                {
                    // Timing updates are always a flat amount of data.
                    int written = 7 * NetworkManager.ServerManager.Clients.Count;
                    _networkTrafficStatistics.AddOutboundPacketIdData(PacketId.TimingUpdate, string.Empty, written, gameObject: null, asServer: true);
                }
                #endif
            }
        }

        /// <summary>
        /// Called on client when server sends a timing update.
        /// </summary>
        /// <param name = "ta"></param>
        internal void ParseTimingUpdate(Reader reader)
        {
            #if DEVELOPMENT && !UNITY_SERVER
            if (_networkTrafficStatistics != null)
            {
                // Timing updates are always a flat amount of data.
                int written = 7;
                _networkTrafficStatistics.AddInboundPacketIdData(PacketId.TimingUpdate, string.Empty, written, gameObject: null, asServer: false);
            }
            #endif
            uint clientTick = reader.ReadTickUnpacked();
            byte replicateQueueFloor = reader.ReadUInt8Unpacked();
            // Don't adjust timing on server.
            if (NetworkManager.IsServerStarted)
                return;

            /* Ticks this client fell behind the server while paced are the pacing's
             * own, so they are not corrected as drift below. */
            bool paced = _pacedSinceTimingUpdate;
            _pacedSinceTimingUpdate = false;
            /* A report that arrives behind a newer one is about an older interval, and
             * would pace by a floor already drained past. */
            uint reportTick = LastPacketTick.LastRemoteTick;
            if (reportTick > _lastReplicateQueueReportTick)
            {
                _lastReplicateQueueReportTick = reportTick;
                PaceReplicateQueue(replicateQueueFloor, clientTick);
            }
            /* This should never be possible since the server is sending a tick back
             * that the client previously sent. In other words, the value returned should
             * always be in the past. */
            if (LocalTick < clientTick)
                return;

            /* Use the last ordered remote tick rather than
             * lastPacketTick. This will help with out of order
             * packets where the timing update sent before
             * the remote tick but arrived after. By using ordered
             * remote tick we are comparing against however many
             * ticks really passed rather than the difference
             * between the out of order/late packet. */
            uint lastPacketTick = LastPacketTick.RemoteTick;
            // Set Tick based on difference between localTick and clientTick, added onto lastPacketTick.
            uint prevTick = Tick;
            // Added ticks for delay in reading packet.
            const uint socketReadDelay = 1;
            uint nextTick = (LocalTick - clientTick) / 2 + lastPacketTick + socketReadDelay;
            long difference = (long)nextTick - (long)prevTick;
            Tick = nextTick;

            // Maximum difference allowed before resetting values.
            const int maximumDifference = 4;
            // Difference is extreme, reset to default timings. Client probably had an issue.
            if (Mathf.Abs(difference) > maximumDifference)
            {
                _adjustedTickDelta = TickDelta;
            }
            // Otherwise adjust the delta marginally.
            else if (difference != 0 && !paced)
            {
                /* A negative tickDifference indicates the client is
                 * moving too fast, while positive indicates too slow. */
                bool speedUp = difference > 0;
                ChangeAdjustedTickDelta(speedUp);
            }
        }
        #endregion

        /// <summary>
        /// Sets the TickRate to use. This value is not synchronized, it must be set on client and server independently.
        /// </summary>
        /// <param name = "value">New TickRate to use.</param>
        public void SetTickRate(ushort value)
        {
            TickRate = value;
            TickDelta = 1d / TickRate;
            _adjustedTickDelta = TickDelta;
        }

        #region UNITY_EDITOR
        private void OnValidate()
        {
            /* Physics mode sets Physics.simulationMode and Time.fixedDeltaTime, which outside play mode are the
             * project settings: they were saved with the project, applied to every scene, and baked into builds.
             * At runtime the same values are applied on initialization, and Unity reverts them when play mode exits. */
            if (!Application.isPlaying)
                return;

            SetInitialValues();
        }
        #endregion
    }
}
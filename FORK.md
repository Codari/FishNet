# Codari's fork of FishNet

This is [FirstGearGames/FishNet](https://github.com/FirstGearGames/FishNet) with a small set of
changes, made so it installs as a UPM git package with no UGUI and beside Netcode for GameObjects.
Nothing here is sent upstream. Everything that differs from upstream is listed below; whoever merges
the next upstream version keeps each of these.

Install it from a git URL pinned to a commit:

```json
"com.firstgeargames.fishnet": "https://github.com/Codari/FishNet.git?path=Assets/FishNet#<commit>"
```

## What differs from upstream

### 1. No UGUI or TextMeshPro

FishNet's networking core never uses UGUI. These did, and are deleted:

- `Assets/FishNet/Demos/` and `Demos.meta`, the whole folder: the `FishNet.Demos` assembly uses UGUI
  in its scripts, prefabs and scenes.
- Four GameKit utilities that use UGUI and that nothing in FishNet references, under
  `Assets/FishNet/Runtime/Plugins/GameKit/Dependencies/Utilities/`:
  `LayoutGroups.cs`, `Types/ScrollbarValueSetter.cs`, `Types/PointerMonoBehaviour.cs` and
  `Types/Canvases/FloatingImage.cs`.
- Two TextMeshPro ones in the same place, which compiled only under `#if TEXTMESHPRO`:
  `Types/Canvases/OptionButton.cs` and `Types/Canvases/ImageOptionButton.cs`.
- Each with its `.meta`.

And two edits:

- `Runtime/Plugins/GameKit/Dependencies/GameKit.Dependencies.asmdef` no longer references
  `GUID:6055be8ebefd69e48b49212b09b47b2f` (`Unity.TextMeshPro`), and its `TEXTMESHPRO`
  `versionDefines` entry is gone.
- `Assets/FishNet/package.json` no longer depends on `com.unity.ugui`. This one matters most: a
  git package installs its dependencies, so with the line in place UPM brings ugui back.

What stays: `Canvas`, `CanvasGroup` and `RectTransform` (the built-in `com.unity.modules.ui`
module, not the ugui package), and the IMGUI `OnGUI` code.

### 2. Three codegen helpers have GUIDs of their own

FishNet's `CodeGenerating/ILCore/` copied three files from Netcode for GameObjects together with
their `.meta` files, so each had the same GUID as an NGO file:

| File | Upstream GUID (= NGO's) | Ours |
|---|---|---|
| `FNPostProcessorAssemblyResolver.cs` | `2c247f4266b2864eb96e6a9ae6557d31` | `fe7c230653e21779d8a064a025dc1e51` |
| `FNPostProcessorReflectionImporter.cs` | `484e8ad8c4dde382ea67036b32935ef1` | `69be0c491ad3600157042f8c3b6de5f5` |
| `FNPostProcessorReflectionImporterProvider.cs` | `f9273a5dad109ab0783891e36c983080` | `5a004e273d38aa626e8d325d07d8f8d0` |

Under `Assets/`, Unity quietly gives one of two clashing files a new GUID. A git package is
read-only, so with NGO installed Unity keeps NGO's files and ignores FishNet's ("The asset will be
ignored"), and `Unity.FishNet.Codegen` fails with `CS0246` in `ILCoreHelper.cs`. They are plain
editor-only codegen classes that nothing serializes a reference to, so new GUIDs break nothing.
Needed only while NGO is in the same project, harmless otherwise.

### 3. No Mirror upgrade tool

`Assets/FishNet/Upgrading/` (`MirrorUpgrade.cs`, `UpgradeFromMirrorMenu.cs`) is deleted. It has no
asmdef, so inside a package Unity reports that it "will not be compiled", and nothing references it.

### 4. A scene outside Build Settings is sent by its name

`Runtime/Managing/Scened/SceneLookupData.cs`, the `SceneLookupData(Scene)` constructor. Upstream
takes the name from `SceneUtility.GetScenePathByBuildIndex(scene.buildIndex)`, which is empty for a
scene outside Build Settings (Addressables, a content directory, a scene loaded by path), so
clients were asked to load `''`. When that path is empty it uses `scene.name`, which a custom scene
processor can map to the scene it loads.

### 5. A copy of a placed object loses its SceneId when it is spawned, not when it wakes

Upstream 4.7.3 cleared `SceneId` in `NetworkObject.Awake` whenever `gameObject.scene.buildIndex == -1`,
meant for an `Instantiate` copy of a placed object (FishNet #1034). That also caught every object
placed in a scene outside Build Settings: it lost its id before FishNet scanned the scene, and was
never spawned. The decision moves to `Spawn`, where FishNet has already scanned every loaded scene:

- `Runtime/Object/NetworkObject/NetworkObject.cs`, `Awake`: the clear is deleted.
- `Runtime/Object/NetworkObject/NetworkObject.Serialized.cs`: a `[NonSerialized] FoundInSceneScan`
  flag. An `Instantiate` copy never inherits it.
- `Runtime/Utility/Extension/Scenes.cs`, `GetSceneNetworkObjects`: at run time, sets the flag on each
  object it returns that has a `SceneId`. FishNet's own scans (a scene loading, the server starting,
  a client authenticating) all go through it.
- `Runtime/Managing/Server/Object/ServerObjects.cs`, `Spawn`: `ClearCopiedSceneIds` unsets the
  `SceneId` of each `NetworkObject` in the spawned hierarchy that has one but no flag.

A copy that already exists when a scan runs is flagged like a placed object. In the same scene as
its original, the scan reports the duplicate `SceneId` as an error.

### 6. A client paces its tick to drain its replicate queue on the server (`4.7.4+3`)

With `_dropExcessiveReplicates` on, the server runs one of a client's queued replicates a tick and the
client sends one a tick, so a queue that a burst of late packets filled never drains: the client's
input delay stays at its worst burst so far, up to `_maximumServerReplicates` + 1 ticks. Upstream's
timing update aligns the client's tick with the server's and never reads the queue. Now the server
reports the queue's standing depth in the timing update, and the client lengthens its next second of
ticks just enough to send the excess fewer replicates. No input is lost, and the server still runs
one replicate a tick. Off by default (`_replicateQueuePacing` 0), and then nothing behaves
differently except the extra byte and the version string. (Codari/ProjectOmega #459, option 4; OMG-976.)

- `Runtime/Managing/NetworkManager.cs`: `FISHNET_VERSION` is `"4.7.4+3"`. The timing update's wire
  changed, and FishNet's handshake refuses a peer whose string differs, so a `+2` peer is turned away
  at connect instead of misreading every timing update. **A change to the wire bumps this string**
  along with `package.json` (§ Versions). FishNet's own editor code reads only the part before the
  first `.` (`ScriptingDefines`) or compares it whole (the prefab generator's rebuild check).
- `Runtime/Managing/Prediction/PredictionManager.cs`:
  - Two client settings, `_replicateQueueTarget` (2; its tooltip asks for at least the link's jitter)
    and `_replicateQueuePacing` (0 to 5, in percent; `MAXIMUM_REPLICATE_QUEUE_PACING`). **The cap
    stays at 5 because of the smoother**: `UniversalTickSmoother.SetMovementMultiplier`, which
    `NetworkTickSmoother` runs, slows a graphic to no less than 0.95 when not moving immediately, and a
    tick lengthened 5% needs 1 / 1.05, about 0.952: 0.2% to spare. (Its moving-immediately branch
    floors at 0.5, so it is not the limit.) Reasoned from the code, not watched in a build. Each
    setting has `Get`/`Set` methods. `GetReplicateQueuePace` works out the pace from them and the
    pacing in flight (below); it is public and static, so a project can test it.
  - **`ReconcileToStates`, Appended order, while paced:** the client reconciles the newest state that
    can be reconciled, and disposes of the older ones before it. While paced, the server sends its
    states at the server's rate and the client reconciles one per tick of its slower clock, so without
    this the backlog grows by the ticks drained, up to `RemoveExcessiveStates`' cap, and stands once
    the pacing ends: corrections reaching the owner that much later for the rest of the session. The
    newest state is the server's state after the older ones, so the replay from it covers whatever
    they corrected. This is chosen over dropping one state per tick drained: it removes only what a
    newer state supersedes, keeps no count to fall out of step with the states actually sent (a
    server sends none for an object that has stopped changing), and collapses to one state a tick
    as Inserted order does, but keeps the newest, whereas Inserted keeps the oldest. Its limit,
    shared with Inserted order and the cap: with several predicted objects, one whose last resends
    sit only in the disposed states misses that correction until it changes again (an object that
    has stopped changing sends no further state).
    Not paced, nothing changes.
- `Runtime/Managing/Prediction/Editor/PredictionManagerEditor.cs`: draws both settings under Client.
- `Runtime/Object/NetworkBehaviour/NetworkBehaviour.Prediction.cs`, `Replicate_NonAuthoritative`: on
  the server, after each tick's replicate, what is still queued is sampled on the owner
  (`NetworkConnection.SampleReplicateQueue`). A client host's own objects are not sampled.
- `Runtime/Connection/NetworkConnection.Prediction.cs`: the fewest queued since the last timing update,
  **the minimum over every replicate of every object the connection owns**, so one queue that runs dry
  keeps the client from pacing at all. Each update takes it (`TakeReplicateQueueFloor`) and keeps it as
  `ReplicateQueueFloor`, 0 when nothing was sampled. That is the delay that stood the whole interval,
  which jitter did not use.
- `Runtime/Managing/Timing/TimeManager.cs`:
  - **The wire.** `TimingUpdate` carries one more byte, the floor, after the tick, so it is now 7
    bytes.
  - **The pace.** On a client, `ParseTimingUpdate` keeps the floor (`ReplicateQueueFloor`, public)
    and sets a pace: the excess past the target spread over the next `TimingTickInterval` ticks,
    capped at the pacing percentage. `PacedTickDelta`, the adjusted tick delta lengthened by that
    pace, replaces `_adjustedTickDelta` in `UpdateNormalizedDeltaTime`, `IncreaseTick` and
    `GetPreciseTick`; `TickDelta`, the step every tick simulates, is untouched.
  - **The tick percent.** `GetTickPercentAsDouble`, and `GetTickPercentAsByte` through it, divide
    `_elapsedTickTime` by `TickDelta` lengthened by the pace (`TickPercent`), so a paced tick reads 0
    to 1 rather than up to 1.05. This differs from `GetPreciseTick`'s `PacedTickDelta` on purpose:
    upstream divides the percent by `TickDelta` and the precise tick by `_adjustedTickDelta`, which
    disagree by the alignment's own percent or so, and that is upstream's to settle. So unpaced, and
    always on a server, the percent is upstream's `_elapsedTickTime / TickDelta` exactly. The pace ends with its
    last tick (`CountPacedTick`), so a lost update cannot leave a client paced
    (`IsPacingReplicateQueue` while it runs).
  - **The pacing in flight.** A report's floor shows only the pacing whose replicates had reached the
    server when it was taken. By the time the report arrives the client has paced about a round trip
    more, and asking for the floor's whole excess again would drain `excess + rate × RTT`: under the
    target at 200 ms and dry, a held tick for that player, from about 600 ms at the cap. So the client
    subtracts what it has paced since the tick the report echoes (`ParseTimingUpdate`'s `clientTick`:
    the server's estimate of this client's newest packet tick when it sent the report, which bounds
    the replicates the floor can contain). Every tick adds its pace to a running total
    (`_replicateQueuePaced`), kept as each tick began in a 256-tick ring (`_replicateQueuePacedAt`);
    the in-flight amount is the total now less the total as the tick after the echo began
    (`PacedSince`), clamped to the ring, and `GetReplicateQueuePace` takes it off the floor
    (`inFlight`). No round-trip estimate is used, and at pacing 0 the total stays 0. Modelled, not
    measured: with it, a queue of 11 drains to the target of 2 and no lower at round trips of 0 to
    800 ms; without it, to 1 from 200 ms and to 0 from 600 ms. Left over: during an uplink stall the
    echo runs on past what arrived, so less is subtracted and the drain can still overshoot by the
    stall's share. **Choose the target at least the link's jitter in ticks** (its tooltip says so):
    what stands under it is the margin a late packet uses before the server holds a tick.
  - **Reordering.** A timing update whose packet's server tick is not newer than the last one the
    pacing applied does not pace: it reports an older interval, by a floor already drained past.
    The alignment below still reads it as upstream does.
  - **The alignment.** A timing update after a paced tick does not nudge `_adjustedTickDelta`, since
    the ticks the client fell behind are the pacing's own. It still sets `Tick`, and still resets
    past a difference of 4. A whole interval at the 5 % cap falls 2.86 ticks behind, and the
    difference is a whole number with a tick of noise either way, so **the cap leaves no room for
    noise**: on a jittery link a paced second can read as 4 and past, and FishNet then resets the
    adjusted delta to `TickDelta`, as it does for any extreme difference. Harmless: the pace is kept
    apart from the adjusted delta, and the alignment nudges back from nominal as it always has.
  - **A client that stops** forgets the pace and the last report (`ResetReplicateQueuePacing`).

### 7. A server can make its ticks from scaled frame time (`4.7.4+4`)

Upstream makes ticks from `Time.unscaledDeltaTime`, which does not follow `Time.captureDeltaTime`, so a
server cannot be stepped one tick a frame, as fast as its frames go: an offline simulation with no
clients, such as a bot-only match a trainer advances (Codari/ProjectOmega OMEGA-736, #773). Now
`TimeManager.SetUseScaledFrameTime(true)` makes ticks from `Time.deltaTime`, which follows capture and
`Time.timeScale`; with `Time.captureDeltaTime` set to `TickDelta` and the frame rate uncapped, every
frame is one tick. Off by default, and nothing behaves differently until code switches it on, except
the version string.

- `Runtime/Managing/Timing/TimeManager.cs`:
  - `_useScaledFrameTime`, **not serialized**: a saved scene or prefab cannot switch it on, only code
    can. `UseScaledFrameTime` reads it.
  - `SetUseScaledFrameTime(bool)` returns whether the setting is now the value asked for. **Switching
    it on is refused** while a remote client is certainly present (a client started without the server, or a
    server client other than the host's own, § 9 and § 10), since a remote client's prediction and its
    replicate pacing (§ 6) are measured in real time.
  - `GetFrameDeltaTime()` is the one read of a frame's time for ticks, used by `IncreaseTick` and
    `UpdateNormalizedDeltaTime` (which works out a frame's ticks by the same test). **While the option
    is on, a frame on which a client counts as remote makes its ticks from unscaled time**, logged
    once for a client that is certainly remote (§ 10), so a server with a remote client never makes its
    ticks from scaled time.
    Only the ticks fall back: Unity's game time and physics keep whatever `Time.captureDeltaTime` the
    caller set, so a caller that sees a client undoes its capture itself.
  - Keep `Time.timeScale` at 1 while it is on: `NormalizedDeltaTime` scales by it again.
  - A frame whose `Time.deltaTime` is `TickDelta` rounded to a float counts as exactly `TickDelta`: a
    float 1/60 is about 8.7e-10 s over the double, and the remainder would otherwise creep up to a frame
    of two ticks about once in 1.9e7 frames.
  - Physics is untouched: with `PhysicsMode.Unity` it steps on Unity's own Fixed Timestep, which
    follows capture too, so a server left at 0.02 still takes about 0.83 physics steps a tick.
- `Runtime/Managing/NetworkManager.cs`: `FISHNET_VERSION` is `"4.7.4+4"`, with `package.json` (§ Versions).
  The wire is unchanged.

### 8. An override of a `[MakePublic]` virtual is made public too, so CoreCLR loads FishNet (`4.7.4+5`)

At compile time the codegen makes every method marked `[MakePublic]` public
(`FishNetILPP.ModifyMakePublicMethods`). Six of these methods are virtual, all `protected internal` on
`SyncBase`: `OnStartCallback`, `OnStopCallback`, `WriteDelta`, `WriteFull`, `Read` and `ResetState`. Their
overrides in `SyncVar`, `SyncList`, `SyncDictionary`, `SyncHashSet`, `SyncTimer` and `SyncStopwatch` carry no
attribute, so upstream leaves them `protected internal`. An override with less access than the method it
overrides is invalid IL. Mono and IL2CPP load it without checking, but **CoreCLR refuses the type**:
`TypeLoadException: Derived method 'Read' in type 'FishNet.Object.Synchronizing.SyncVar`1' ... cannot reduce access`,
thrown while FishNet.Runtime's types are registered, so a CoreCLR player stops at start-up
(Codari/ProjectOmega OMEGA-806).

- `CodeGenerating/ILCore/FishNetILPP.cs`:
  - `ModifyMakePublicMethods` collects the virtuals it makes public, then `MakeOverridesPublic` makes public
    every override of them in the same module: a virtual, non-`newslot` method whose type's base chain, within
    the module, declares one of them with the same name, parameter types and return type.
  - Access is set by replacing the value under `MethodAttributes.MemberAccessMask` (`SetPublic`). Upstream's
    `&= ~Assembly; |= Public` gives public for every starting access, but only by accident: access is a value,
    not a set of flags.
  - Only overrides in FishNet's own assemblies are reached, since the pass runs only on them. Codegen's generated
    overrides in other assemblies are public already (`PUBLIC_VIRTUAL_ATTRIBUTES`). **Not covered:** a custom
    `SyncBase` subclass written in another assembly. C# emits its overrides as `protected`, which CoreCLR would
    refuse the same way. Codari/ProjectOmega has none.
- `Runtime/Object/NetworkBehaviour/NetworkBehaviour.Prediction.cs`: `Replicate_Replay_Start` is marked
  `[MakePublic]`, like its siblings `EmptyReplicatesQueueIntoHistory_Start` and `Reconcile_Client_Start`.
  Upstream left it `internal`, while the prediction codegen writes a public override of it into every user
  NetworkBehaviour with a replicate (`PredictionProcessor`). CoreCLR refuses an override of a method its assembly
  cannot see: `TypeLoadException: Method 'Replicate_Replay_Start' on type '...NetworkedPlayerController' ... is
  overriding a method that is not visible from that assembly`.
- Widening access changes nothing for Mono or IL2CPP. Nothing in the runtime behaves differently, and the wire is
  unchanged.
- `Runtime/Managing/NetworkManager.cs`: `FISHNET_VERSION` is `"4.7.4+5"`, with `package.json`.

### 9. Scaled frame time allows a host's own client (`4.7.4+6`)

§ 7 refused scaled frame time while any client existed, a host's own client included, so a test host that
needs its own client (to read what a client is sent) still ran at real time. A host's own client shares the
server's `NetworkManager` and its ticks (`LocalTick` is `Tick` on a server), so it is now allowed; a remote
client is still refused (Codari/ProjectOmega OMEGA-866; Ryan's go for this change, 2026-12-07). Off by
default as before: nothing behaves differently until code switches the option on, except the version string.

- `Runtime/Managing/Timing/TimeManager.cs`:
  - `HasRemoteClientsForFrameTime()` replaces `HasClientsForFrameTime()`: true while a client is started
    without the local server, or the server has a client whose connection is not the local one
    (`NetworkConnection.IsLocalClient`). `SetUseScaledFrameTime` and `GetFrameDeltaTime` ask it. § 10
    replaces it with `GetRemoteClientsForFrameTime()`, which also covers the host's own client before it is
    authenticated.
  - **The ping counts ticks alone while ticks come from scaled time** (`TicksFromScaledFrameTime`).
    `TrySendPing` waits for both `PingInterval` of ticks and of real time on a `Stopwatch`, since adjusted
    ticks can run fast or slow. Under scaled time ticks are the only clock, and a host's own client sends
    nothing else: its replicates run in place, never sent. The server's client timeout
    (`ServerManager.CheckClientTimeout`) counts **ticks** since a connection's last packet, so at one tick a
    frame a ping each real second could let the default 60 s of ticks pass between pings at about 3,600
    frames a second, and the server would kick its own client. Counted in ticks, the host's client pings
    every `PingInterval` of ticks, as at real time. `RoundTripTime` was in ticks already (`ModifyPing`).
- Checked on the host path, unchanged:
  - **Prediction and reconcile:** a server discards state updates (`PredictionManager.ParseStateUpdate`) and
    a host's client ignores replicates sent from the server (`NetworkBehaviour.Prediction`), so a host's
    client neither reconciles nor replays.
  - **Replicate pacing and the queue floor (§ 6):** `ParseTimingUpdate` returns on a server, and a host's own
    objects are not sampled, so the host's client is never paced.
  - **`_lastMultipleTicksTime`** is set only on a frame that makes more than one tick, which a frame captured
    at `TickDelta` never does (§ 7's exact `TickDelta`), so `CanPingPong` keeps answering.
  - **Real-time timers that stay real time:** the client's server timeout (`ClientManager`, real seconds,
    which a faster clock only fills with more packets), the transport's, the scene manager's
    "processed scenes recently" windows, the hash grid's update interval (`HashGridCondition` only) and the
    reconcile throttle (a pure client's). Each counts real seconds against a clock that runs faster, so it
    fires no sooner than at real time.
- **Shared ticks, not shared delivery.** A host's own client shares the server's ticks, but it is still sent
  everything over the transport, and what it sends (RPCs, broadcasts, pings) goes over the transport too; only
  its replicates run in place. With an in-process transport that hands a packet over within the frame's
  passes, the host's client is one tick behind the server, as at 60 Hz. **With Tugboat it is behind by real
  time:** its loopback is a LiteNetLib peer like any other, and LiteNetLib's logic thread sends every
  `UpdateTime` (15 ms) of real time. At 60 Hz that is inside a tick; at one tick a frame it is as many ticks as
  frames in those milliseconds, dozens at a fast frame rate. So under scaled time, a caller that waits a number
  of ticks for its own client to be sent something, or for the server to receive what that client sent, can
  read before it arrived, and a check that something was refused can pass because the request never got there.
  Such a caller waits for the message itself, or uses an in-process transport (Codari/ProjectOmega did, for
  its fast-clock host fixtures, after one passed vacuously over Tugboat).
- `Runtime/Managing/NetworkManager.cs`: `FISHNET_VERSION` is `"4.7.4+6"`, with `package.json`.
  The wire is unchanged.

### 10. A host's own client before it is authenticated (`4.7.4+7`)

§ 9 knew a host's own client by `NetworkConnection.IsLocalClient`, which is true only from the client's
authentication. `ServerManager` adds the connection to `Clients` at the transport's connect
(`Transport_OnRemoteConnectionState`), but the client is told which connection it is only by the server's
`Authenticated` message (`ClientManager.ParseAuthenticated` sets `ClientManager.Connection`), after the version
check and the authenticator, which can take any number of frames. In that window the host's connection counted
as remote: `SetUseScaledFrameTime(true)` was refused with a warning about a remote client that did not exist,
and with the option already on the fall-back to unscaled time was logged, which spent the one warning a real
remote client arriving later would get. The same happened as the host's client left: `ClientManager.Connection`
goes back to the empty connection at the client's stop, while the server holds the connection until the
transport reports the disconnect. Soren's review of Codari/FishNet#4; Ryan's go for this change, 2026-12-07.

Nothing in FishNet tells the host's connection from a remote one before authentication. A transport knows
only connection ids; Tugboat's loopback is a UDP peer from 127.0.0.1 like a client in another process on the
same machine; `Transport.IsLocalTransport` is true only for an offline transport (Yak, a stub here), and
nothing in the runtime reads it. Telling them apart would need a new handshake message, a wire change for a
debugging aid. So the window stays, and is made harmless:

- `Runtime/Managing/Timing/TimeManager.cs`:
  - `GetRemoteClientsForFrameTime()` replaces `HasRemoteClientsForFrameTime()` and answers `FrameTimeClients`:
    `None`, `MaybeHostsOwn` or `Remote`. A server connection is the host's own if it `IsLocalClient` or is the one
    the host's client was last told (`_hostsOwnConnection`, set on `ClientManager.OnAuthenticated` while the
    server is started, cleared when the server stops), so it is still known while it leaves. While this
    process's client is starting or started at its transport (`_localClientConnecting`, from
    `ClientManager.OnClientConnectionState`) and not yet authenticated, **one** connection not known to be its
    own is `MaybeHostsOwn`; two or more are `Remote`, since only one can be its own; any while the host's
    client is authenticated, or none is starting, are `Remote`.
  - **Ticks still fall back for `MaybeHostsOwn`**, unlogged. It may really be remote, and the host's own
    client cannot ping before it is authenticated (`IncreaseTick` pings only while `IsClientStarted`, which
    needs authentication, and a ping from an unauthenticated connection is kicked as an exploit), while the
    server's client timeout counts ticks: at one tick a frame a slow authenticator could see the server time
    out its own client. Ticks come from scaled time from the frame the host's client is authenticated.
  - `SetUseScaledFrameTime(true)` is refused, and the fall-back logged, only for `Remote`. Switched on during
    the window, it is accepted.
  - `TicksFromScaledFrameTime()` (the ping, § 9) is true only for `None`.
- `Runtime/Managing/NetworkManager.cs`: `FISHNET_VERSION` is `"4.7.4+7"`, with `package.json`.
  The wire is unchanged.

## Branches

- `main`, the default branch: released versions, the commits consuming projects pin.
- `dev`: changes being prepared for the next `+N`, merged into `main` when released.
- `upstream`: FirstGearGames' `main`, exactly as they publish it. Nothing of ours is ever committed
  to it, so it only moves by fast-forward, and `git diff upstream main` shows everything this file
  lists.

## Versions

`package.json` carries upstream's version plus `+N`, our build of that version: `4.7.4+1`,
`4.7.4+2`, then `4.7.5+1` after merging upstream's 4.7.5. `+N` is SemVer build metadata ("the same
version, built differently"), so it does not read as a pre-release. Each release is tagged with
the same string.

`NetworkManager.FISHNET_VERSION` carries the same string from `4.7.4+3` on (§ 6): FishNet refuses a
peer whose string differs, so peers of two builds whose wire differs are refused at connect.

UPM decides what to install by the commit in `packages-lock.json`, not by this version, so a
consuming project updates by changing the `#<commit>` in its manifest. Pin the hash rather than the
tag: a tag can be moved, a hash cannot.

## Merging a new upstream version

Do not use GitHub's **Sync fork** button: it merges upstream straight into `main` with nothing
checked, and the version is not reset.

1. Once per clone: `git remote add fishnet https://github.com/FirstGearGames/FishNet.git` and
   `git config remote.fishnet.tagOpt --no-tags`. The remote is `fishnet`, not `upstream`, so that
   `upstream` names only the branch. It fetches no tags because FishNet's are not ours to publish:
   their `4.7.4` tag is on a first 4.7.4R commit (`a3627529`) that contained FishNet Pro code, which
   they replaced on `main` (`a2e2c3e1`) without moving the tag. Never push their tags here.
2. Bring `upstream` level with theirs: `git fetch fishnet`, then
   `git push origin fishnet/main:refs/heads/upstream`. Git refuses that push unless it is a
   fast-forward, so a commit made on `upstream` by mistake shows up here rather than being merged.
3. Branch off `main`, e.g. `update/4.7.5`, and merge `upstream`.
4. Settle the conflicts. Most are modify/delete on the files deleted above: keep them deleted
   (`git rm`). If upstream changed one of the three `FNPostProcessor*.cs.meta` files, keep our GUID.
5. Look for new UGUI or TextMeshPro uses, and a `com.unity.ugui` line back in `package.json`:
   `git grep -n -e "UnityEngine.UI" -e "UnityEngine.EventSystems" -e "TMPro" -e "com.unity.ugui"`.
   Delete or strip what turns up and add it to this file.
6. Set `package.json` to the new upstream version with `+1`, and `FISHNET_VERSION`
   (`Runtime/Managing/NetworkManager.cs`) to the same string: the merge brings upstream's back.
7. Merge into `main`, tag the commit with the version, and push `main` and the tag. Merge `main`
   into `dev` too, so the next changes start from the new version.
8. In each consuming project, re-pin the manifest to the new commit hash, open the editor and check
   that it compiles with no ugui in `packages-lock.json`.

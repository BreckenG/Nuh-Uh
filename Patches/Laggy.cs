using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using ExitGames.Client.Photon;
using UnityEngine;
using UnityEngine.SceneManagement;
using GorillaLocomotion.Gameplay;
using GorillaTag.Cosmetics;
using GorillaTag.Shared.Scripts;
using GorillaTagScripts.Builder;
using UnityEngine.XR;
using System.Reflection;
using Photon.Voice.Unity;

namespace NuhUh;

public static class Laggy
{
	const double NetMin = 0.10;
	const double TheirMin = 0.025;
	const int MaxActors = 64;
	const int MaxMarked = 2048;
	const string LagReason = "lagging the whole lobby for way too long";

	static readonly double TickSecs = 1.0 / Stopwatch.Frequency;
	static readonly Dictionary<int, long> totals = new( MaxActors );
	static readonly Frames[] history = new Frames[5];
	static readonly Dictionary<GameObject, Thing> marked = new();
	static readonly HashSet<BuilderPieceParticleEmitter> emitters = new();
	static readonly List<BuilderPieceParticleEmitter> emitList = new();
	static readonly Dictionary<int, Load> actors = new();
	static readonly List<Load> order = new();
	static readonly List<int> gone = new();
	static readonly HashSet<GameObject> seen = new();
	static readonly HashSet<GameObject> worn = new();
	static readonly Dictionary<Vector3Int, int> cells = new();
	static readonly Dictionary<Component, Stashed> stash = new();
	static readonly Dictionary<GameObject, List<Component>> touched = new();
	static readonly List<Component> restore = new();
	static readonly List<Component> tmp = new();
	static readonly List<Nap> napping = new();
	static readonly List<Component> comps = new( 16 );
	static readonly Stack<(Transform node, int next, bool cosmetic)> stack = new( 64 );
	static readonly Comparison<Load> ByScore = ( a, b ) => a.score.CompareTo( b.score );

	static Chunk cur = new();
	static Chunk prev = new();
	static Frames win;
	static Room room;
	static double hz = 90;
	static double hzCheck;
	static double pauseUntil;
	static double judgeTimer;
	static double level;
	static double heldFor;
	static double nextLook;
	static double chonkUntil;
	static long allTicks;
	static long unpackAt;
	static int mainThread;
	static int slot;
	static int bozo;
	static int strikes;
	static int viewCount;
	static int round;
	static int pileIdx;
	static int thingIdx;
	static bool counting;
	static bool inPump;
	static bool readingViews;
	static bool looking;
	static bool hideAll;
	static bool active;
	static float pressure;
	static Thing thing;
	static Load pile;
	static Allowance budget;
	static Allowance startBudget;
	static Transform myRig;
	static SkinnedMeshRenderer skin;
	static AudioSource voice;
	static NonAllocDictionary<int, PhotonView>.ValueIterator views;
	[ThreadStatic] static int blamed;

	enum ThingKind { Rig, View, Borrowed, Piece, Rope, Drip }

	record struct Clock( int Who, long Start, long Unpack );
	record struct Thing( GameObject obj, int actor, ThingKind kind, Component who = null );
	record struct Stashed( GameObject thing, Component owner, int round, int particles, AudioClip clip );
	record struct Nap( Component bit, AudioClip clip, double wakeAt );
	record struct Lap( int before, long began );

	sealed class Chunk
	{
		public long Pumped;
		public long Theirs;
		public readonly Dictionary<int, long> Actors = new( MaxActors );

		public void Clear() {
			Pumped = Theirs = 0;
			Actors.Clear();
		}
	}

	sealed class Load
	{
		public readonly List<Thing> things = new();
		public int actor;
		public int weight;
		public float score;
		public bool blocked;
		public bool quiet;
	}

	struct Frames
	{
		public int Count;
		public double Duration;
		public double Longest;
		public double Net;
		public double WorstNet;
		public double Theirs;
		public double WorstTheirs;

		public bool Add( double dt, Chunk c )
		{
			var net = Math.Min( dt, c.Pumped * TickSecs );
			var rem = Math.Min( dt, c.Theirs * TickSecs );
			if ( dt * hz <= 1.05 || net <= dt * NetMin || rem <= dt * TheirMin )
				net = rem = 0;
			Add( new Frames { Count = 1, Duration = dt, Longest = dt, Net = net, WorstNet = net,
				Theirs = rem, WorstTheirs = rem } );
			return rem > 0;
		}

		public void Add( in Frames o )
		{
			Count += o.Count;
			Duration += o.Duration;
			Longest = Math.Max( Longest, o.Longest );
			Net += o.Net;
			WorstNet = Math.Max( WorstNet, o.WorstNet );
			Theirs += o.Theirs;
			WorstTheirs = Math.Max( WorstTheirs, o.WorstTheirs );
		}

		public double HowBad()
		{
			var frameSlow = ( Duration - Longest ) * hz / ( Count - 1 );
			var netSlow = Math.Max( 0, Net - WorstNet ) * hz / ( Count - 1 );
			var slow = Slide( 1 + Math.Min( frameSlow - 1, netSlow ), 1.10, 1.70 );
			var busy = Slide( ( Net - WorstNet ) / Duration, NetMin, 0.35 );
			var remote = Slide( ( Theirs - WorstTheirs ) / Duration, TheirMin, 0.125 );
			return slow * Math.Min( busy, remote );
		}
	}

	struct Allowance
	{
		public int systems;
		public int particles;
		public int lights;
		public int sounds;
		public int awake;
		public int objects;
		public int trails;
		public int ropes;
		public int vertices;

		public Allowance( float p )
		{
			var t = Mathf.SmoothStep( 0f, 1f, Mathf.InverseLerp( 0.2f, 1f, p ) );
			systems = (int)Mathf.Lerp( 240, 24, t );
			particles = (int)Mathf.Lerp( 60000, 4500, t );
			lights = (int)Mathf.Lerp( 48, 4, t );
			sounds = (int)Mathf.Lerp( 96, 14, t );
			awake = (int)Mathf.Lerp( 160, 24, t );
			objects = (int)Mathf.Lerp( 512, 48, t );
			trails = (int)Mathf.Lerp( 128, 12, t );
			ropes = (int)Mathf.Lerp( 32, 4, t );
			vertices = (int)Mathf.Lerp( 2000000, 100000, t );
		}

		public bool Over( in Allowance s, in Allowance zero ) =>
			s.systems - systems > zero.systems || s.particles - particles > zero.particles ||
			s.lights - lights > zero.lights || s.sounds - sounds > zero.sounds || s.awake - awake > zero.awake ||
			s.objects - objects > zero.objects || s.trails - trails > zero.trails || s.ropes - ropes > zero.ropes ||
			s.vertices - vertices > zero.vertices;
	}

	public static void Init()
	{
		mainThread = Environment.CurrentManagedThreadId;
		Nuh.NewRoom += ResetRoom;
		Nuh.NewRoom += PutAllBack;
		SceneManager.sceneLoaded += ( _, _ ) => Pause();
		SceneManager.sceneUnloaded += _ => Pause();
		Pause( 4 );
		var go = new GameObject( "NuhUh.Lag" ) { hideFlags = HideFlags.HideAndDontSave };
		UnityEngine.Object.DontDestroyOnLoad( go );
		go.AddComponent<Babysitter>();

		var et = typeof( BuilderPieceParticleEmitter );
		var owned = new HarmonyMethod( typeof( Laggy ), nameof( OwnerChanged ) );
		After( typeof( SinglePool ), nameof( SinglePool.Instantiate ), nameof( Rented ) );
		After( typeof( SinglePool ), nameof( SinglePool.Destroy ), nameof( Returned ) );
		After( typeof( SlingshotProjectile ), nameof( SlingshotProjectile.Launch ), nameof( Launched ) );
		After( typeof( BuilderPiece ), nameof( BuilderPiece.SetParentHeld ), nameof( Grabbed ) );
		After( typeof( GorillaRopeSwing ), nameof( GorillaRopeSwing.SetVelocity ), nameof( Swung ) );
		After( typeof( TransferrableObject ), nameof( TransferrableObject.SetTargetRig ), nameof( Snatched ) );
		After( et, nameof( BuilderPieceParticleEmitter.StartParticles ), nameof( EmitterOn ) );
		After( et, nameof( BuilderPieceParticleEmitter.StopParticles ), nameof( EmitterOff ) );
		After( et, nameof( BuilderPieceParticleEmitter.OnPieceDestroy ), nameof( EmitterOff ) );
		After( typeof( VRRig ), nameof( VRRig.OnDisable ), nameof( Removed ) );
		After( typeof( PhotonView ), nameof( PhotonView.OnPreNetDestroy ), nameof( Removed ) );
		After( typeof( BuilderPiece ), nameof( BuilderPiece.OnReturnToPool ), nameof( Removed ) );
		Nuh.Hook( AccessTools.PropertySetter( typeof( PhotonView ), nameof( PhotonView.OwnerActorNr ) ),
			"owner setter", postfix: owned );
		Nuh.Hook( AccessTools.PropertySetter( typeof( PhotonView ), nameof( PhotonView.ControllerActorNr ) ),
			"controller setter", postfix: owned );
	}

	static bool OnMain => Environment.CurrentManagedThreadId == mainThread;
	static bool Sane( double rate ) => rate >= 32 && rate <= 240;
	static double Slide( double v, double lo, double hi ) => Math.Max( 0, Math.Min( 1, ( v - lo ) / ( hi - lo ) ) );

	static double ScreenHz()
	{
		var tagger = GorillaTagger.Instance;
		var fixedHz = 1.0 / Time.fixedDeltaTime;
		if (tagger.ForcePerfRefreshRate && Sane(fixedHz))
			return fixedHz;
		if (tagger.activeXRDisplay != null && tagger.activeXRDisplay.TryGetDisplayRefreshRate(out var rate) &&
			Sane(rate))
			return rate;
		return Sane(XRDevice.refreshRate) ? XRDevice.refreshRate : 90;
	}

	static Clock StartClock( int actor )
	{
		if ( Nuh.IsMe( actor ) || !ReferenceEquals( room, PhotonNetwork.CurrentRoom ) ||
			room?.GetPlayer( actor ) is not { IsInactive: false, IsLocal: false } )
			return default;
		Nuh.Timed = actor;
		return new( actor, Stopwatch.GetTimestamp(), 0 );
	}

	static void StopClock( Clock t )
	{
		if ( t.Who == 0 )
			return;
		var ticks = Stopwatch.GetTimestamp() - t.Start;
		Nuh.Timed = 0;
		if ( !counting || ticks < 0 || !ReferenceEquals( room, PhotonNetwork.CurrentRoom ) )
			return;
		ticks += t.Unpack;
		if ( ticks <= 0 )
			return;
		Nuh.Charge( t.Who, ticks * TickSecs );
		if ( !inPump )
			cur.Pumped += ticks;
		cur.Theirs += ticks;
		AddUp( cur.Actors, t.Who, ticks );
	}

	static void AddUp( Dictionary<int, long> costs, int actor, long ticks )
	{
		if ( costs.TryGetValue( actor, out var before ) || costs.Count < MaxActors )
			costs[actor] = before + ticks;
	}

	[HarmonyPatch( typeof( PhotonHandler ), "Dispatch" )]
	static class Pump
	{
		[HarmonyPriority( Priority.First )]
		static void Prefix( out long __state )
		{
			__state = 0;
			if ( !counting || inPump || !OnMain )
				return;
			__state = Stopwatch.GetTimestamp();
			inPump = true;
		}

		[HarmonyPriority( Priority.Last )]
		static void Finalizer( long __state )
		{
			if ( __state == 0 )
				return;
			var took = Stopwatch.GetTimestamp() - __state;
			inPump = false;
			if ( counting && took > 0 )
				cur.Pumped += took;
		}
	}

	[HarmonyPatch( typeof( PeerBase ), nameof( PeerBase.DeserializeMessageAndCallback ) )]
	static class Unpack
	{
		static void Prefix( out bool __state )
		{
			__state = counting && inPump && Nuh.Timed == 0 && unpackAt == 0 && OnMain;
			if ( __state )
				unpackAt = Stopwatch.GetTimestamp();
		}

		static void Finalizer( bool __state )
		{
			if ( __state )
				unpackAt = 0;
		}
	}

	[HarmonyPatch( typeof( LoadBalancingClient ), nameof( LoadBalancingClient.OnEvent ) )]
	static class Blame
	{
		[HarmonyPriority( Priority.First + 1 )]
		static void Prefix( LoadBalancingClient __instance, EventData __0, out Clock __state )
		{
			__state = default;
			if ( !counting || !OnMain || __instance != PhotonNetwork.NetworkingClient ||
				Nuh.Timed != 0 || __0.Code >= EventCode.Leave )
				return;
			__state = StartClock( __0.Sender );
			if ( __state.Who != 0 && unpackAt != 0 )
				__state.Unpack = __state.Start - unpackAt;
		}

		[HarmonyPriority( Priority.Last )]
		static void Finalizer( Clock __state ) => StopClock( __state );
	}

	[HarmonyPatch( typeof( PhotonNetwork ), "OnSerializeRead" )]
	static class Synced
	{
		[HarmonyPriority( Priority.First + 1 )]
		static void Prefix( Player __1, out Clock __state )
		{
			__state = default;
			if ( counting && Nuh.Timed == 0 && __1 != null && !__1.IsLocal && OnMain )
				__state = StartClock( __1.ActorNumber );
		}

		[HarmonyPriority( Priority.Last )]
		static void Finalizer( Clock __state )
		{
			StopClock( __state );
		}
	}

	static void CheckFrame( double dt )
	{
		if ( win.Add( dt, prev ) )
		{
			allTicks += prev.Theirs;
			foreach ( var kv in prev.Actors )
				AddUp( totals, kv.Key, kv.Value );
		}
		prev.Clear();
		( prev, cur ) = ( cur, prev );
		if ( win.Duration < 0.2 || win.Count < 3 )
			return;

		history[slot] = win;
		slot = ( slot + 1 ) % history.Length;
		Frames all = default;
		for ( var i = history.Length - 1; i >= 0 && all.Duration < 1; i-- )
			all.Add( history[( slot + i ) % history.Length] );
		level = Math.Max( win.HowBad(), all.HowBad() );

		double p = Nuh.Pressure;
		if ( level < ( p > 0 ? 0.03 : 0.08 ) )
			level = 0;
		if ( level == 0 || Math.Abs( level - p ) > 0.04 )
		{
			p += ( level - p ) * ( 1 - Math.Exp( -Math.Min( win.Duration, 0.5 ) / ( level > p ? 0.12 : 1.2 ) ) );
			Nuh.Pressure = p <= 0.01 ? 0 : (float)p;
		}
		win = default;
	}

	static void ResetStrikes()
	{
		bozo = strikes = 0;
		heldFor = 0;
	}

	static void Judge( double took )
	{
		var actor = 0;
		long ticks = 0;
		long second = 0;
		long total = 0;
		if ( Nuh.Pressure >= 0.55f && level >= 0.4 && allTicks != 0 )
			foreach ( var kv in totals )
			{
				if ( kv.Value <= 0 || Nuh.IsMe( kv.Key ) || Nuh.Cooked( kv.Key ) )
					continue;
				total += kv.Value;
				if ( kv.Value > ticks )
				{
					second = ticks;
					ticks = kv.Value;
					actor = kv.Key;
				}
				else if ( kv.Value > second )
					second = kv.Value;
			}

		if ( actor == 0 || ticks < total * 0.6 || ticks < second * 3 || ticks * TickSecs < took * 0.18 ||
			room.GetPlayer( actor ) is not { IsLocal: false, IsInactive: false } )
		{
			ResetStrikes();
			return;
		}
		if ( actor != bozo )
		{
			ResetStrikes();
			bozo = actor;
		}

		heldFor += Math.Min( took, 0.65 );
		if ( heldFor < 3 + strikes )
			return;
		if ( strikes < 3 )
		{
			Nuh.Bonk( actor, LagReason, 3 * ++strikes, Why.Lag );
			return;
		}
		Nuh.Cook( actor, LagReason, Why.Lag );
		ResetStrikes();
	}

	static void Pause( double seconds = 1.5 )
	{
		pauseUntil = Math.Max( pauseUntil, Nuh.Now + seconds );
		Nuh.Pressure = 0;
		if ( !counting )
			return;
		counting = false;
		level = 0;
		cur.Clear();
		prev.Clear();
		win = default;
		Array.Clear( history, 0, history.Length );
		totals.Clear();
		allTicks = 0;
		ResetStrikes();
	}

	static void ResetRoom()
	{
		room = null;
		Pause( 4 );
	}

	static void LagCheck()
	{
		var live = PhotonNetwork.InRoom && !PhotonNetwork.OfflineMode ? PhotonNetwork.CurrentRoom : null;
		if ( !ReferenceEquals( live, room ) )
		{
			ResetRoom();
			room = live;
		}
		var now = Nuh.Now;
		if ( room == null || now < pauseUntil )
			return;
		if ( !PhotonNetwork.IsMessageQueueRunning || SceneManager.sceneCount != SceneManager.loadedSceneCount ||
			!SceneManager.GetActiveScene().isLoaded || CustomMapLoader.IsLoading() )
		{
			Pause();
			return;
		}
		if ( now >= hzCheck )
		{
			var rate = ScreenHz();
			var changed = counting && Math.Abs( hz - rate ) > 2;
			hzCheck = now + 2;
			hz = rate;
			if ( changed )
			{
				Pause();
				return;
			}
		}

		double dt = Time.unscaledDeltaTime;
		if ( !counting )
		{
			counting = true;
			judgeTimer = 0;
			return;
		}
		if ( !( dt > 0 ) || double.IsInfinity( dt ) )
		{
			Pause();
			return;
		}
		CheckFrame( dt );
		judgeTimer += dt;
		if ( judgeTimer < 0.5 )
			return;
		Judge( judgeTimer );
		judgeTimer = 0;
		totals.Clear();
		allTicks = 0;
	}

	static int Who( NetPlayer p ) => p is PunNetPlayer { PlayerRef: { IsLocal: false } r } ? r.ActorNumber : -1;
	static int RigWho( VRRig rig ) =>
		!rig || rig.isOfflineVRRig ? -1 : rig.creator == null ? 0 : Who( rig.creator );
	static bool Theirs( int actor ) => actor > 0 && Nuh.MyNumber > 0 && !Nuh.IsMe( actor );
	static bool Same( VRRig rig, int actor ) => !rig || RigWho( rig ) == actor;
	static bool Far( Vector3 p ) => myRig && ( p - myRig.position ).sqrMagnitude > 324f;

	static bool ItemSame( TransferrableObject item, int actor )
	{
		VRRig owner = item.ownerRig;
		VRRig holder = item.targetRig;
		if ( ( !owner && !holder ) || !Same( owner, actor ) || !Same( holder, actor ) )
			return false;
		var share = item.worldShareableInstance;
		if ( !share )
			return true;
		var guard = share.guard;
		return guard && Who( guard.currentOwner ) == actor && Who( guard.actualOwner ) == actor;
	}

	static VRRig SplashRig( object fx ) => fx switch
	{
		VRRig rig => rig,
		VRRigSerializer s => s.vrrig,
		_ => ( (RoomSystem.ImpactFxContainer)fx ).targetRig
	};

	static int ShotBy( Component c )
	{
		if ( c is PaperPlaneThrowable plane )
		{
			var owner = RigWho( plane.ownerRig );
			return Theirs( owner ) && ItemSame( plane, owner ) ? owner : -1;
		}
		if ( c is ProjectileShooterCosmetic gun )
		{
			var actor = gun.isLocal ? -1 : RigWho( gun.rig );
			var item = gun.transferrableObject;
			return item && !ItemSame( item, actor ) ? -1 : actor;
		}
		return marked.TryGetValue( c.gameObject, out var shot ) ? shot.actor : -1;
	}

	static Exception DoneBlaming( int was, Exception e )
	{
		var actor = blamed;
		blamed = was;
		return e == null || !Theirs( actor ) ? e : Nuh.Eat( e, "fx" );
	}

	static Exception DoneLap( Lap t, Exception e )
	{
		var actor = blamed;
		if ( t.before == 0 && actor != Rpcs.Caller && Theirs( actor ) )
			Nuh.Charge( actor, ( Stopwatch.GetTimestamp() - t.began ) * TickSecs );
		return DoneBlaming( t.before, e );
	}

	static void After( Type t, string name, string fix ) =>
		Nuh.Hook( AccessTools.Method( t, name ), name, postfix: new HarmonyMethod( typeof( Laggy ), fix ) );

	static void Rented( GameObject __result )
	{
		if ( !__result )
			return;
		Forget( __result );
		if ( Theirs( blamed ) )
			Mark( __result, blamed, ThingKind.Borrowed );
	}

	static void Returned( GameObject __0 )
	{
		if ( __0 && !__0.activeSelf )
			Forget( __0 );
	}
	static void Launched( SlingshotProjectile __instance, NetPlayer __2 ) =>
		Mark( __instance.gameObject, Who( __2 ), ThingKind.Borrowed );
	static void Grabbed( BuilderPiece __instance, int __1 ) => Mark( __instance.gameObject, __1, ThingKind.Piece );

	static void Swung( GorillaRopeSwing __instance, PhotonMessageInfoWrapped __3 )
	{
		if ( __3.senderID > 0 && !__instance.isIdle )
			Mark( __instance.gameObject, __3.senderID, ThingKind.Rope );
	}

	static void Snatched( TransferrableObject __instance, VRRig __0 )
	{
		if ( __0 && __0.isOfflineVRRig )
			UnstashUnder( __instance.transform, null );
	}

	static void EmitterOn( BuilderPieceParticleEmitter __instance )
	{
		if ( PhotonNetwork.InRoom && emitters.Count < MaxMarked )
			emitters.Add( __instance );
	}
	static void EmitterOff( BuilderPieceParticleEmitter __instance ) => emitters.Remove( __instance );

	static void Removed( Component __instance )
	{
		Forget( __instance.gameObject );
		if ( __instance is VRRig )
			UnstashUnder( null, __instance );
	}

	static void OwnerChanged( PhotonView __instance )
	{
		if ( __instance.AmOwner || __instance.IsMine )
			Forget( __instance.gameObject );
	}

	[HarmonyPatch]
	static class Splashes
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			yield return AccessTools.Method( typeof( VRRig ), "PlaySplashEffect" );
			yield return AccessTools.Method( typeof( VRRig ), "SpawnVFXEffect" );
			yield return AccessTools.Method( typeof( VRRigSerializer ), nameof( VRRigSerializer.OnHandTapRPCShared ) );
			yield return AccessTools.Method( typeof( RoomSystem.ImpactFxContainer ),
				nameof( RoomSystem.ImpactFxContainer.OnPlayFX ) );
			yield return AccessTools.Method( typeof( RoomSystem.LaunchProjectileContainer ),
				nameof( RoomSystem.LaunchProjectileContainer.OnPlayFX ) );
		}

		static void Prefix( object __instance, out int __state )
		{
			__state = blamed;
			blamed = RigWho( SplashRig( __instance ) );
		}

		static Exception Finalizer( Exception __exception, int __state )
		{
			return DoneBlaming( __state, __exception );
		}
	}

	[HarmonyPatch]
	static class Fired
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			yield return AccessTools.Method( typeof( PaperPlaneThrowable ),
				nameof( PaperPlaneThrowable.LaunchProjectileLocal ) );
			yield return AccessTools.Method( typeof( ProjectileShooterCosmetic ),
				nameof( ProjectileShooterCosmetic.Shoot ) );
			yield return AccessTools.Method( typeof( SlingshotProjectile ),
				nameof( SlingshotProjectile.SpawnImpactEffect ) );
			yield return AccessTools.Method( typeof( FirecrackerProjectile ), nameof( FirecrackerProjectile.Detonate ),
				new[] { typeof( Vector3 ), typeof( Vector3 ) } );
			yield return AccessTools.Method( typeof( BuilderPiece ), nameof( BuilderPiece.PlayFX ) );
			yield return AccessTools.Method( typeof( BuilderProjectile ), "SpawnImpactEffect" );
		}

		static void Prefix( Component __instance, out Lap __state )
		{
			__state = new( blamed, Stopwatch.GetTimestamp() );
			blamed = ShotBy( __instance );
		}

		static Exception Finalizer( Lap __state, Exception __exception ) => DoneLap( __state, __exception );
	}

	[HarmonyPatch( typeof( BuilderProjectileLauncher ), "OnStateChanged" )]
	static class BlockShot
	{
		static void Prefix( NetPlayer __1, out Lap __state )
		{
			__state = new( blamed, Stopwatch.GetTimestamp() );
			blamed = Who( __1 );
		}

		static Exception Finalizer( Lap __state, Exception __exception ) => DoneLap( __state, __exception );
	}

	static void Mark( GameObject obj, int actor, ThingKind kind )
	{
		if ( !obj )
			return;
		if ( marked.TryGetValue( obj, out var old ) )
		{
			if ( old.actor == actor && old.kind == kind )
				return;
			Forget( obj );
		}
		if ( marked.Count < MaxMarked && Theirs( actor ) )
			marked[obj] = new( obj, actor, kind );
	}

	static void Forget( GameObject obj )
	{
		marked.Remove( obj );
		if ( !touched.Remove( obj, out var list ) )
			return;
		for ( var i = list.Count - 1; i >= 0; i-- )
			PutBack( list[i] );
	}

	static void UnstashUnder( Transform under, Component owner )
	{
		if ( stash.Count == 0 || ( under is null && owner is null ) || ( under is not null && !under ) )
			return;
		foreach ( var kv in stash )
			if ( owner is not null ? ReferenceEquals( kv.Value.owner, owner ) :
				kv.Key && kv.Key.transform.IsChildOf( under ) )
				tmp.Add( kv.Key );
		foreach ( var c in tmp )
			Unstash( c );
		tmp.Clear();
	}

	static bool WakeUp( Component c, AudioClip clip )
	{
		if ( c is ParticleSystem ps )
		{
			if ( !ps.gameObject.activeInHierarchy )
				return false;
			if ( ps.isPaused )
				ps.Play( false );
		}
		else if ( c is AudioSource s )
		{
			if ( !s.isActiveAndEnabled )
				return false;
			if ( s.loop && s.clip == clip )
				s.UnPause();
		}
		return true;
	}

	static void WakeNappers()
	{
		var now = Nuh.Now;
		for ( var i = napping.Count - 1; i >= 0; i-- )
		{
			var n = napping[i];
			if ( n.bit && now <= n.wakeAt && !stash.ContainsKey( n.bit ) && !WakeUp( n.bit, n.clip ) )
				continue;
			napping[i] = napping[^1];
			napping.RemoveAt( napping.Count - 1 );
		}
	}

	static bool RigFixesIt( Renderer r )
	{
		var rig = r.GetComponentInParent<VRRig>();
		if ( !rig || rig.deactivatedRenderers.Count == 0 )
			return false;
		if ( !rig.deactivatedRenderers.Contains( r ) )
			rig.deactivatedRenderers.Add( r );
		return true;
	}

	static bool HidesItself( Renderer r ) => r.GetComponentInParent<PaperPlaneThrowable>() ||
		r.GetComponentInParent<Breakable>() || r.GetComponentInParent<PickupableCosmetic>();

	static void PutBack( Component c )
	{
		if ( !stash.Remove( c, out var h ) || !c )
			return;
		if ( c is Renderer r )
		{
			if ( !RigFixesIt( r ) )
				r.forceRenderingOff = false;
		}
		else if ( c is Light l )
			l.enabled = true;
		else if ( c is ParticleSystem ps ? ps.isPaused : c is AudioSource s && s.loop && s.clip == h.clip )
		{
			if ( !WakeUp( c, h.clip ) && napping.Count < 1024 )
				napping.Add( new( c, h.clip, Nuh.Now + 30 ) );
		}
	}

	static void Unlist( GameObject obj, Component c )
	{
		if ( !touched.TryGetValue( obj, out var list ) )
			return;
		list.Remove( c );
		if ( list.Count == 0 )
			touched.Remove( obj );
	}

	static void Unstash( Component c )
	{
		if ( !stash.TryGetValue( c, out var h ) )
			return;
		Unlist( h.thing, c );
		PutBack( c );
	}

	static void Track( Component c )
	{
		if ( !touched.TryGetValue( thing.obj, out var list ) )
			touched[thing.obj] = list = new();
		list.Add( c );
	}

	static bool Save( Component c, int particles = 0 )
	{
		var owner = thing.kind is ThingKind.Rig or ThingKind.Drip ? thing.who : null;
		if ( stash.TryGetValue( c, out var h ) )
		{
			if ( h.thing != thing.obj )
			{
				Unlist( h.thing, c );
				Track( c );
			}
			var most = Math.Max( h.particles, particles );
			stash[c] = h with { thing = thing.obj, owner = owner, round = round, particles = most };
			return true;
		}
		if ( stash.Count >= 8192 )
			return false;
		Track( c );
		stash[c] = new( thing.obj, owner, round, particles, c is AudioSource s ? s.clip : null );
		return true;
	}

	static void PutAllBack()
	{
		restore.Clear();
		tmp.AddRange( stash.Keys );
		foreach ( var c in tmp )
			Unstash( c );
		tmp.Clear();
		touched.Clear();
		marked.Clear();
		emitters.Clear();
		actors.Clear();
		order.Clear();
		stack.Clear();
		comps.Clear();
		seen.Clear();
		worn.Clear();
		emitList.Clear();
		views = default;
		readingViews = false;
		thing = default;
		pile = null;
		myRig = null;
		skin = null;
		voice = null;
		looking = active = false;
		nextLook = chonkUntil = 0;
	}

	static int ViewWho( PhotonView v )
	{
		if ( !v || !v.isRuntimeInstantiated || v.IsMine || v.AmOwner || v.IsRoomView ||
			Nuh.IsMe( v.CreatorActorNr ) )
			return -1;
		return v.OwnerActorNr > 0 ? v.OwnerActorNr : 0;
	}

	static bool NotTheirs( PhotonView v ) => v.IsMine || v.AmOwner || v.CreatorActorNr == Nuh.MyNumber ||
		( v.OwnerActorNr > 0 && v.OwnerActorNr != thing.actor );

	static void Add( Thing t )
	{
		if ( !actors.TryGetValue( t.actor, out var a ) )
		{
			if ( actors.Count >= MaxActors )
				return;
			actors[t.actor] = a = new() { actor = t.actor };
		}
		if ( a.things.Count == 0 )
			order.Add( a );
		a.things.Add( t );
	}

	static void StartLook()
	{
		round++;
		WakeNappers();
		seen.Clear();
		cells.Clear();
		order.Clear();
		gone.Clear();
		foreach ( var a in actors.Values )
		{
			if ( a.things.Count == 0 )
				gone.Add( a.actor );
			a.things.Clear();
		}
		foreach ( var a in gone )
			actors.Remove( a );

		myRig = null;
		var me = Nuh.MyNumber;
		var rigCount = 0;
		var rigs = VRRigCache.ActiveRigs;
		for ( var i = 0; i < Math.Min( 64, rigs.Count ); i++ )
		{
			var rig = rigs[i];
			if ( !rig || !rig.gameObject.activeInHierarchy )
				continue;
			if ( rig.isOfflineVRRig )
			{
				myRig = rig.transform;
				continue;
			}
			var actor = RigWho( rig );
			if ( actor < 0 || actor == me )
				continue;
			Add( new( rig.gameObject, actor, ThingKind.Rig, rig ) );
			rigCount++;
		}
		foreach ( var t in marked.Values )
			if ( t.actor != me )
				Add( t );
		emitList.Clear();
		emitList.AddRange( emitters );
		views = PhotonNetwork.PhotonViewCollection;
		viewCount = 0;
		readingViews = true;

		pressure = Mathf.Clamp01( Nuh.Pressure );
		var now = Nuh.Now;
		var tight = now < chonkUntil;
		budget = new( tight ? pressure : 0f );
		if ( rigCount > 19 )
			budget.vertices /= 2;
		stack.Clear();
		pileIdx = thingIdx = 0;
		looking = true;
		nextLook = now + ( pressure > 0.4f ? 0.18 : pressure < 0.05f && !tight && stash.Count == 0 ? 1.0 : 0.5 );
	}

	static void CountEmitters()
	{
		var e = emitList[^1];
		emitList.RemoveAt( emitList.Count - 1 );
		if ( !e )
		{
			emitters.Remove( e );
			return;
		}
		if ( !emitters.Contains( e ) )
			return;
		var systems = e.particles;
		if ( systems == null )
			return;
		for ( var i = 0; i < Math.Min( 64, systems.Count ); i++ )
		{
			var ps = systems[i];
			if ( !ps || !ps.gameObject.activeInHierarchy || !ps.isPlaying )
				continue;
			budget.systems--;
			budget.particles -= ps.particleCount;
		}
	}

	static void ReadViews()
	{
		for ( var i = 0; i < 128; i++ )
		{
			if ( viewCount++ >= 8192 || !views.MoveNext() )
			{
				readingViews = false;
				views = default;
				Score();
				return;
			}
			var v = views.Current;
			var actor = ViewWho( v );
			if ( actor >= 0 )
				Add( new( v.gameObject, actor, ThingKind.View, v ) );
		}
	}

	static void Score()
	{
		var sus = strikes > 0 ? bozo : -1;
		foreach ( var a in order )
		{
			var share = a.actor > 0 ? Nuh.Slice( a.actor ) : 0;
			a.blocked = Nuh.Cooked( a.actor );
			a.quiet = a.blocked || a.actor == sus ||
				( pressure >= 0.85f && share >= 0.55f && Nuh.Spent( a.actor ) >= 0.025 );
			a.score = a.actor == 0 ? -1 : a.quiet ? 100000 : share * 100 + a.things.Count * 2 + a.weight;
			a.weight = 0;
		}
		order.Sort( ByScore );
		startBudget = budget;
	}

	static bool OverBudget()
	{
		foreach ( var a in order )
			if ( a.quiet )
				return true;
		return budget.Over( startBudget, new Allowance( 0f ) );
	}

	static bool Holding( BuilderPiece piece )
	{
		if ( !piece )
			return false;
		var holder = piece.heldByPlayerActorNumber;
		var state = piece.state;
		return ( holder == thing.actor && state is BuilderPiece.State.Grabbed or BuilderPiece.State.AttachedToArm ) ||
			( holder < 0 && state == BuilderPiece.State.Dropped );
	}

	static bool Valid()
	{
		if ( !thing.obj || !thing.obj.activeInHierarchy || thing.actor == Nuh.MyNumber )
		{
			if ( thing.kind is ThingKind.Rope or ThingKind.Piece or ThingKind.Borrowed &&
				marked.TryGetValue( thing.obj, out var old ) && old.actor == thing.actor && old.kind == thing.kind )
				Forget( thing.obj );
			return false;
		}
		if ( thing.kind == ThingKind.View )
			return ViewWho( (PhotonView)thing.who ) == thing.actor;
		if ( thing.kind is ThingKind.Rig or ThingKind.Drip )
			return RigWho( (VRRig)thing.who ) == thing.actor;
		if ( !marked.TryGetValue( thing.obj, out var live ) || live.actor != thing.actor || live.kind != thing.kind )
			return false;
		if ( thing.kind != ThingKind.Piece || Holding( thing.obj.GetComponent<BuilderPiece>() ) )
			return true;
		Forget( thing.obj );
		return false;
	}

	static void Rig()
	{
		var rig = (VRRig)thing.who;
		skin = rig.mainSkin;
		voice = rig.voiceAudio;
		worn.Clear();
		var items = rig.cosmetics;
		for ( var i = 0; i < Math.Min( items.Count, 1024 ); i++ )
		{
			var item = items[i];
			if ( !item || !item.activeInHierarchy || ( myRig && item.transform.IsChildOf( myRig ) ) ||
				!worn.Add( item ) )
				continue;
			if ( !item.transform.IsChildOf( thing.obj.transform ) )
				pile.things.Add( new( item, thing.actor, ThingKind.Drip, thing.who ) );
		}
	}

	static void Rope()
	{
		var rope = thing.obj.GetComponent<GorillaRopeSwing>();
		if ( !rope || rope.isIdle || rope.localPlayerOn )
		{
			marked.Remove( thing.obj );
			return;
		}
		if ( ( --budget.ropes >= 0 && !pile.blocked ) || !Far( thing.obj.transform.position ) || rope.hasPlayers )
			return;
		rope.SetIsIdle( true, false );
		marked.Remove( thing.obj );
	}

	static void StartThing()
	{
		if ( !Valid() || seen.Contains( thing.obj ) )
			return;
		if ( thing.kind == ThingKind.Rope )
		{
			Rope();
			return;
		}
		hideAll = false;
		skin = null;
		voice = null;
		if ( thing.kind == ThingKind.Rig )
			Rig();
		else if ( thing.kind != ThingKind.Drip )
		{
			var over = --budget.objects < 0;
			hideAll = thing.actor > 0 && ( pile.blocked || ( over && Far( thing.obj.transform.position ) ) ||
				( thing.kind == ThingKind.Borrowed && budget.objects < -128 ) );
		}
		stack.Push( ( thing.obj.transform, -1, thing.kind == ThingKind.Drip ) );
	}

	static bool CanTouch( Transform node )
	{
		if ( !node || !node.gameObject.activeInHierarchy || !node.IsChildOf( thing.obj.transform ) )
			return false;
		var v = node.GetComponentInParent<PhotonView>();
		if ( v && NotTheirs( v ) )
			return false;
		var rig = node.GetComponentInParent<VRRig>();
		if ( rig && RigWho( rig ) != thing.actor )
			return false;
		var item = node.GetComponentInParent<TransferrableObject>();
		if ( item && !ItemSame( item, thing.actor ) )
			return false;
		var piece = node.GetComponentInParent<BuilderPiece>();
		return !piece || ( thing.kind == ThingKind.Piece && piece.gameObject == thing.obj && Holding( piece ) );
	}

	static void Step()
	{
		var ( node, next, cosmetic ) = stack.Pop();
		if ( !node )
			return;
		if ( next >= 0 )
		{
			if ( next >= node.childCount )
				return;
			stack.Push( ( node, next + 1, cosmetic ) );
			stack.Push( ( node.GetChild( next ), -1, cosmetic ) );
			return;
		}

		var obj = node.gameObject;
		if ( !obj.activeInHierarchy || ( obj != thing.obj && marked.ContainsKey( obj ) ) || !seen.Add( obj ) )
			return;
		if ( thing.kind == ThingKind.Rig && worn.Contains( obj ) )
			cosmetic = true;
		node.GetComponents( comps );
		foreach ( var c in comps )
		{
			if ( ( c is PhotonView v && NotTheirs( v ) ) ||
				( c is TransferrableObject t && !ItemSame( t, thing.actor ) ) ||
				( c is VRRig rig && RigWho( rig ) != thing.actor ) )
				return;
			if ( c is BuilderPiece && ( thing.kind != ThingKind.Piece || obj != thing.obj ) )
			{
				seen.Remove( obj );
				return;
			}
		}
		if ( node.childCount != 0 )
			stack.Push( ( node, 0, cosmetic ) );
		foreach ( var c in comps )
		{
			if ( c is ParticleSystem ps )
				Particle( ps );
			else if ( c is Light l )
				Lamp( l );
			else if ( c is AudioSource s )
				Sound( s );
			else if ( c is Rigidbody b )
				Body( b );
			else if ( c is Renderer r )
				Render( r, cosmetic );
		}
	}

	static bool Hide( Component c, bool over ) =>
		thing.actor > 0 && ( over || hideAll || pile.quiet ) && CanTouch( c.transform );

	static void Particle( ParticleSystem ps )
	{
		var paused = stash.TryGetValue(ps, out var h) && ps.isPaused;
		var n = paused ? h.particles : ps.particleCount;
		if (!paused && !ps.isPlaying && n == 0)
			return;
		pile.weight += 1 + n / 250;
		budget.particles -= n;
		if (!Hide(ps, --budget.systems < 0 || budget.particles < 0))
			return;
		if (ps.main.loop && (paused || ps.isPlaying) && Save(ps, n) && !paused)
			ps.Pause(false);
		if (!paused && n > 0)
			ps.Clear(false);
	}

	static void Lamp( Light l )
	{
		if (!l.enabled && !stash.ContainsKey(l))
			return;
		pile.weight += 4;
		if (Hide(l, --budget.lights < 0) && Save(l) && l.enabled)
			l.enabled = false;
	}

	static void Sound( AudioSource s )
	{
		if (s == voice || !s.enabled || (!s.isPlaying && !stash.ContainsKey(s)) || s.GetComponentInParent<Speaker>())
			return;
		pile.weight += 2;
		if (!Hide(s, --budget.sounds < 0))
			return;
		if (s.loop && s.clip && Save(s))
		{
			if (s.isPlaying)
				s.Pause();
		}
		else if (s.isPlaying)
			s.Stop();
	}

	static void Body( Rigidbody b )
	{
		if (b.isKinematic || b.IsSleeping())
			return;
		pile.weight += 3;
		var over = --budget.awake < 0;
		var p = b.position;
		var crowded = false;
		if (Nuh.Sane(p, 100000f))
		{
			var cell = Vector3Int.FloorToInt(p * 2f);
			cells.TryGetValue(cell, out var n);
			if (n != 0 || cells.Count < 4096)
				cells[cell] = n + 1;
			crowded = n >= 24;
		}
		var goofy = !Nuh.Sane(b.linearVelocity, 500f) || !Nuh.Sane(b.angularVelocity, 1000f);
		if (thing.actor <= 0 || !(goofy || crowded || (Far(p) && (hideAll || pile.blocked || over))) ||
			!CanTouch(b.transform))
			return;
		if (goofy) {
			b.linearVelocity = Vector3.zero;
			b.angularVelocity = Vector3.zero;
		}
		b.Sleep();
	}

	static void Render( Renderer r, bool cosmetic )
	{
		if (!r.enabled || r == skin || (r.forceRenderingOff && !stash.ContainsKey(r)))
			return;
		var hide = hideAll || (cosmetic && pile.quiet);
		if (r is TrailRenderer)
		{
			pile.weight++;
			hide |= --budget.trails < 0 || pile.quiet;
		}
		else if (cosmetic || thing.kind != ThingKind.Rig)
		{
			var mesh = r is SkinnedMeshRenderer sk ? sk.sharedMesh :
				r is MeshRenderer && r.TryGetComponent<MeshFilter>(out var f) ? f.sharedMesh : null;
			if (mesh)
			{
				var n = mesh.vertexCount;
				pile.weight += n / 5000;
				budget.vertices -= n;
				hide |= budget.vertices < 0 && n >= 10000 && Far(r.transform.position);
			}
		}
		if (!hide || thing.actor <= 0 || !CanTouch(r.transform) || (!stash.ContainsKey(r) && HidesItself(r)) ||
			!Save(r))
			return;
		if (r is TrailRenderer tr)
			tr.Clear();
		r.forceRenderingOff = true;
	}

	static void Look()
	{
		if (!PhotonNetwork.InRoom || PhotonNetwork.OfflineMode || Nuh.MyNumber <= 0)
		{
			if (active || marked.Count != 0 || emitters.Count != 0)
				PutAllBack();
			return;
		}
		active = true;
		var now = Nuh.Now;
		if (restore.Count != 0)
		{
			for (var i = 0; i < 12 && restore.Count > 0; i++) {
				Unstash(restore[^1]);
				restore.RemoveAt(restore.Count - 1);
			}
			return;
		}
		if (!looking)
		{
			if (now < nextLook)
				return;
			StartLook();
		}
		if (stack.Count > 0 && !Valid())
			stack.Clear();
		for (var n = 0; n < 512; n++)
		{
			if (n % 8 == 0 && Nuh.Now - now >= 0.00065)
				return;
			if (emitList.Count > 0)
				CountEmitters();
			else if (readingViews)
			{
				ReadViews();
				if (Nuh.Now - now >= 0.00065)
					return;
			}
			else if (stack.Count != 0)
				Step();
			else if (pileIdx >= order.Count)
			{
				looking = false;
				if (OverBudget())
					chonkUntil = Nuh.Now + 4;
				foreach (var kv in stash)
					if (kv.Value.round != round)
						restore.Add(kv.Key);
				return;
			}
			else
			{
				pile = order[pileIdx];
				if (thingIdx >= pile.things.Count)
				{
					pileIdx++;
					thingIdx = 0;
					continue;
				}
				thing = pile.things[thingIdx++];
				StartThing();
			}
		}
	}

	[DefaultExecutionOrder( 32000 )]
	sealed class Babysitter : MonoBehaviour
	{
		void OnDisable()
		{
			ResetRoom();
			PutAllBack();
		}
		void OnApplicationPause( bool paused ) => Pause();
		void OnApplicationFocus( bool focused ) => Pause();

		void LateUpdate()
		{
			try { Look(); }
			catch (Exception e)
			{
				stack.Clear();
				Nuh.Eat(e, "look");
			}
			try { LagCheck(); }
			catch (Exception e)
			{
				Pause();
				Nuh.Eat(e, "lag check");
			}
		}
	}
}

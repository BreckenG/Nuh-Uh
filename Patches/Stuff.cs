using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using ExitGames.Client.Photon;
using GorillaTag.Cosmetics;
using GorillaTagScripts;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;
using Unity.Mathematics;
using Voxels;
using Mine = Voxels.VoxelManager.VoxelMineOperation;
using Net = GorillaTagScripts.BuilderTableNetworking;
using TableState = GorillaTagScripts.BuilderTable.TableState;
using System.Runtime.CompilerServices;

namespace NuhUh;

public static class Stuff
{
	const int MaxSpawns = 64;
	const int MaxBytes = 1 << 20;
	const int MaxPieces = 15000;
	const int MaxDepth = 512;
	const int MaxWalk = 36000;
	const float Far = 100000;
	const float Fast = 10000;

	static readonly Dictionary<int, List<GameObject>> spawned = new();
	static readonly Dictionary<int, PhotonView> rigs = new();
	static readonly Dictionary<string, Kind> kinds = new();
	static readonly Dictionary<string, uint> velArgs = new();
	static readonly ConditionalWeakTable<byte[], Spot> pending = new();
	static readonly string[] labels = new string[256];
	static readonly Allowance noise = new( 512 );
	static readonly Allowance pew = new( 256 );
	static Room pendingRoom;
	static PhotonPrefabPool kindsPool;
	static int kindsCount;
	static bool newRig;
	static int lastSender;
	[ThreadStatic] static int inRpc;

	enum Kind
	{
		None,
		Rig,
		Brain,
		Master
	}

	sealed class Spot {
		public int World;
		public int3 Id;
	}

	sealed class Allowance
	{
		readonly double rate;
		double left;
		double last;

		public Allowance( double r )
		{
			rate = r;
			Refill();
		}

		public void Refill()
		{
			left = 2 * rate;
			last = Nuh.Now;
		}

		public bool Spend()
		{
			var now = Nuh.Now;
			var vibe = 1.0 - Mathf.Clamp01( Nuh.Pressure ) * 0.75;
			left = Math.Min( 2 * rate * vibe, left + ( now - last ) * rate * vibe );
			last = now;
			if ( left < 1 )
				return false;
			left -= 1;
			return true;
		}
	}

	public static void Init()
	{
		Nuh.NewRoom += OnRoom;
		foreach ( var m in Rpcs.GameRpcs() )
		{
			var ps = m.GetParameters();
			uint mask = 0;
			for ( var i = 0; i < ps.Length && i < 32; i++ )
			{
				var t = ps[i].ParameterType;
				var name = ps[i].Name;
				if ( ( t == typeof( Vector3 ) || t == typeof( Vector3[] ) )
					&& ( name.Contains( "veloc", StringComparison.OrdinalIgnoreCase )
					|| name.Contains( "impulse", StringComparison.OrdinalIgnoreCase ) ) )
					mask |= 1u << i;
			}
			if ( mask != 0 )
				velArgs[m.Name] = velArgs.GetValueOrDefault( m.Name ) | mask;
		}
	}

	static void OnRoom()
	{
		spawned.Clear();
		rigs.Clear();
		noise.Refill();
		pew.Refill();
		if ( pendingRoom == null || ReferenceEquals( pendingRoom, PhotonNetwork.CurrentRoom ) )
			return;
		pendingRoom = null;
		VoxelManager._localInitQueue.chunks.Clear();
	}
	static int Sender( PhotonMessageInfo info ) => info.Sender?.ActorNumber ?? 0;

	static bool Remote( PhotonMessageInfo info, out int guy )
	{
		guy = Sender( info );
		return !Nuh.IsMe( guy );
	}

	static bool Nope( int id, string why, int level = 4 )
	{
		Nuh.Nah( id, why, level );
		return false;
	}

	static double Secs( long start ) => ( Stopwatch.GetTimestamp() - start ) / (double)Stopwatch.Frequency;

	static int? SmallInt( object o ) => o switch { int i => i, byte b => b, short s => s, _ => null };

	static int? Int( object o )
	{
		if ( o is Enum ) {
			try { return Convert.ToInt32( o ); }
			catch ( OverflowException ) { return null; }
		}
		return o is long l && l is >= int.MinValue and <= int.MaxValue ? (int)l : SmallInt( o );
	}

	static float? Float( object o ) => o switch
	{
		float f when float.IsFinite( f ) => f,
		double d when double.IsFinite( d ) && Math.Abs( d ) < 1e30 => (float)d,
		_ => SmallInt( o )
	};

	static bool Upto( object o, int max ) => Int( o ) is int n && n >= 0 && n <= max;

	static bool SmallHole( Mine m ) => m.op.radius is > 0 and <= 4096;

	static bool SmallBox( BoundsInt b )
	{
		var s = b.size;
		var m = b.min;
		if ( (uint)s.x >= 2000 || (uint)s.y >= 2000 || (uint)s.z >= 2000 )
			return false;
		if ( m.x < int.MinValue + 256 || m.y < int.MinValue + 256 || m.z < int.MinValue + 256
			|| m.x >= int.MaxValue - s.x || m.y >= int.MaxValue - s.y || m.z >= int.MaxValue - s.z )
			return false;
		return ( s.x + 1L ) * ( s.y + 1L ) * ( s.z + 1L ) <= 2000;
	}

	static (float, float) Rate( int key ) => key switch
	{
		0 or 1 or 15 => ( 30, 80 ),
		3 or 6 => ( 24, 60 ),
		8 => ( 4, 10 ),
		9 or 14 => ( 10, 25 ),
		103 => ( 180, 600 ),
		104 => ( 400, 2000 ),
		105 => ( 100, 300 ),
		106 => ( 60, 200 ),
		_ => ( 0, 0 )
	};

	[HarmonyPatch( typeof( RoomSystem ), "OnEvent", typeof( byte ), typeof( object ), typeof( int ) )]
	static class RoomThings
	{
		[HarmonyPriority( Priority.Low )]
		static bool Prefix( byte code, object data, int source, bool __runOriginal )
		{
			if ( !__runOriginal )
				return false;
			if ( code != 3 || Nuh.IsMe( source ) )
				return true;
			if ( Nuh.Cooked( source ) || data is not object[] { Length: >= 2 } ev || ev[1] is not byte key )
				return false;
			var (rate, burst) = Rate( key );
			if ( rate > 0 && !Nuh.OkQuiet( source, labels[key] ??= "room event " + key, rate, burst ) )
				return false;
			return Check( source, key, ev.Length > 2 ? ev[2] as object[] : null );
		}

		static bool Check( int id, int key, object[] a )
		{
			switch ( key )
			{
				case 0:
					return a is { Length: >= 9 } && a[0] is Vector3 pos && a[1] is Vector3 vel
						&& Nuh.Sane( pos, 10000 ) && Nuh.Sane( vel, Fast )
						&& Upto( a[2], 2 ) && Upto( a[3], 49 ) && a[4] is bool
						&& Upto( a[5], 255 ) && Upto( a[6], 255 ) && Upto( a[7], 255 ) && Upto( a[8], 255 )
						? pew.Spend() : Nope( id, "bad throw" );
				case 1:
					return a is { Length: >= 6 } && a[0] is Vector3 at && Nuh.Sane( at, 10000 )
						&& Float( a[1] ) != null && Float( a[2] ) != null
						&& Float( a[3] ) != null && Float( a[4] ) != null && Upto( a[5], 49 )
						? pew.Spend() : Nope( id, "bad splat" );
				case 3:
					if ( a is not { Length: >= 3 } || Int( a[0] ) == null || Float( a[1] ) is not float vol )
						return Nope( id, "bad room sound" );
					if ( vol is < 0 or > 1 )
						a[1] = Mathf.Clamp01( vol );
					return noise.Spend();
				case 6:
					return a is { Length: >= 2 } && Int( a[0] ) != null && Int( a[1] ) != null
						? noise.Spend() : Nope( id, "bad sparkles" );
				case 9:
					return a is { Length: >= 3 } && a[0] is Vector3 dir && Nuh.Sane( dir, 10000 )
						&& Float( a[1] ) != null
						|| Nope( id, "bad bonk" );
				case 14:
					return noise.Spend();
				case 15:
					return a is { Length: >= 3 } && Int( a[0] ) != null && Upto( a[1], 49 )
						&& a[2] is Vector3 caught && Nuh.Sane( caught, 10000 );
				case 102:
					return a is { Length: 1 } && a[0] is Mine mine && SmallHole( mine );
				case 103:
					return a is { Length: >= 4 } && Upto( a[3], MaxBytes ) || Nope( id, "bad chunk", 6 );
				case 104:
					return a is { Length: 3 } && a[1] is int n && n > 0
						&& a[2] is byte[] buf && n <= buf.Length && buf.Length <= 1000;
				case 105:
					return a is { Length: 3 } && a[1] is BoundsInt box && SmallBox( box );
				case 106:
					if ( a is not { Length: 1 } || a[0] is not Mine[] holes || holes.Length > 20 )
						return false;
					foreach ( var h in holes )
						if ( !SmallHole( h ) )
							return false;
					return true;
			}
			return true;
		}
	}

	static bool Sound( PhotonMessageInfo info, string what, float rate, bool ok )
	{
		if ( !Remote( info, out var id ) )
			return true;
		if ( !ok )
			return Nope( id, "bad " + what );
		return Nuh.OkQuiet( id, what, rate, 2 * rate ) && noise.Spend();
	}

	[HarmonyPatch]
	static class Noises
	{
		[HarmonyPrefix, HarmonyPatch(typeof(TappableManager), nameof(TappableManager.SendOnTapRPC))]
		[HarmonyPatch(typeof(TappableSystem), nameof(TappableSystem.SendOnTapRPC))]
		[HarmonyPriority(Priority.First)]
		static bool Tap(float tapStrength, PhotonMessageInfo info) =>
			Sound(info, "tap thing", 120, float.IsFinite(tapStrength));

		[HarmonyPrefix, HarmonyPatch(typeof(VRRigSerializer), nameof(VRRigSerializer.RPC_PlayHandTap))]
		[HarmonyPriority(Priority.First)]
		static bool HandTap(float tapVolume, PhotonMessageInfo info) =>
			Sound(info, "hand tap", 60, float.IsFinite(tapVolume));
		[HarmonyPrefix, HarmonyPatch(typeof(VRRigSerializer), nameof(VRRigSerializer.OnHandTapRPC))]
		[HarmonyPriority(Priority.First)]
		static bool FloorTap(int audioClipIndex, ref float handTapSpeed, PhotonMessageInfo info)
		{
			if (!Remote(info, out _))
				return true;
			if (!Sound(info, "floor tap", 60, float.IsFinite(handTapSpeed)) || audioClipIndex < 0)
				return false;
			handTapSpeed = Mathf.Clamp(handTapSpeed, 0, 10000);
			return true;
		}

		[HarmonyPrefix, HarmonyPatch(typeof(VRRigSerializer), nameof(VRRigSerializer.RPC_PlayDrum))]
		[HarmonyPriority(Priority.First)]
		static bool Drum(int drumIndex, float drumVolume, PhotonMessageInfo info) =>
			Sound(info, "drum", 120, drumIndex >= 0 && float.IsFinite(drumVolume));

		[HarmonyPrefix, HarmonyPatch(typeof(VRRigSerializer), "RPC_PlaySelfOnlyInstrument")]
		[HarmonyPriority(Priority.First)]
		static bool Note(int selfOnlyIndex, int noteIndex, float instrumentVol, PhotonMessageInfo info) =>
			Sound(info, "note", 60,
				selfOnlyIndex >= 0 && noteIndex is >= 0 and < 1024 && float.IsFinite(instrumentVol));

		[HarmonyPrefix, HarmonyPatch(typeof(VRRigSerializer), nameof(VRRigSerializer.RPC_PlaySplashEffect))]
		[HarmonyPriority(Priority.First)]
		static bool Splash(Vector3 splashPosition, Quaternion splashRotation, float splashScale, float boundingRadius,
			PhotonMessageInfo info) =>
			Sound(info, "splash", 10, Nuh.Sane(splashPosition, 10000) && Nuh.Sane(splashRotation)
				&& float.IsFinite(splashScale) && float.IsFinite(boundingRadius));

		[HarmonyPrefix, HarmonyPatch(typeof(VRRigSerializer), nameof(VRRigSerializer.RPC_PlayGeodeEffect))]
		[HarmonyPriority(Priority.First)]
		static bool Geode(Vector3 hitPosition, PhotonMessageInfo info) =>
			Sound(info, "geode", 6, Nuh.Sane(hitPosition, 10000));
	}

	[HarmonyPatch( typeof( PhotonNetwork ), "OnEvent" )]
	static class WhoSent
	{
		static void Prefix( EventData photonEvent ) => lastSender = photonEvent.Sender;
	}

	static bool Has<T>( GameObject go ) where T : Component => go.GetComponentInChildren<T>( true );

	static void ReadKinds( PhotonPrefabPool pool )
	{
		kinds.Clear();
		kindsPool = pool;
		kindsCount = pool.networkPrefabs.Count;
		foreach ( var item in pool.networkPrefabs )
		{
			var prefab = item.Value.prefab;
			if ( !prefab )
				continue;
			var shared = Has<WorldShareableItem>( prefab ) || Has<GorillaFireball>( prefab )
				|| Has<RCCosmeticNetworkSync>( prefab );
			if ( Has<VRRigSerializer>( prefab ) )
				kinds[item.Key] = Kind.Rig;
			else if ( Has<GameModeSerializer>( prefab ) )
				kinds[item.Key] = Kind.Brain;
			else if ( Has<GorillaSerializerMasterOnly>( prefab ) || item.Value.roomObject && !shared )
				kinds[item.Key] = Kind.Master;
		}
	}

	static Kind KindOf( string name )
	{
		if ( PhotonNetwork.PrefabPool is not PhotonPrefabPool { networkPrefabs: { } list } pool )
			return Kind.None;
		if ( !ReferenceEquals( pool, kindsPool ) || list.Count != kindsCount )
			ReadKinds( pool );
		return kinds.TryGetValue( name, out var k ) ? k : Kind.None;
	}


	static bool Alive( PhotonView view ) =>
		view && view.gameObject.activeSelf && PhotonNetwork.GetPhotonView( view.ViewID ) == view;

	[HarmonyPatch( typeof( PhotonNetwork ), nameof( PhotonNetwork.NetworkInstantiate ),
		typeof( Hashtable ), typeof( Player ) )]
	static class SpawnIn
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( Hashtable networkEvent, out long __state )
		{
			__state = 0;
			newRig = false;
			var guy = lastSender;
			if ( Nuh.IsMe( guy ) )
				return true;
			if ( !Nuh.OkQuiet( guy, "spawns", 8, MaxSpawns ) )
				return false;
			if ( networkEvent?[PhotonNetwork.keyByteZero] is not string name
				|| networkEvent[PhotonNetwork.keyByteSeven] is not int root )
				return false;
			if ( networkEvent[PhotonNetwork.keyByteOne] is Vector3 pos && !Nuh.Sane( pos, Far ) )
				return false;
			if ( networkEvent[PhotonNetwork.keyByteTwo] is Quaternion rot && !Nuh.Sane( rot ) )
				return false;

			var kind = KindOf( name );
			var forRoom = root < PhotonNetwork.MAX_VIEW_IDS;
			if ( forRoom && !Nuh.Master( guy ) )
				return Nope( guy, "spawned room object, not master", 5 );
			if ( forRoom && kind == Kind.Rig || !forRoom && kind is Kind.Brain or Kind.Master )
				return Nope( guy, "spawned with wrong owner", 5 );
			if ( kind == Kind.Brain && GorillaGameModes.GameMode.ActiveNetworkHandler is { } h && h )
				return false;
			if ( kind == Kind.Rig )
			{
				if ( rigs.TryGetValue( guy, out var old ) && Alive( old ) )
					return Nope( guy, "second rig" );
				if ( !Nuh.OkQuiet( guy, "new rig", 0.2f, 3 ) )
					return false;
				newRig = true;
			}

			if ( !spawned.TryGetValue( guy, out var list ) )
				spawned[guy] = list = new List<GameObject>( 8 );
			if ( list.Count >= MaxSpawns )
				list.RemoveAll( ghost => !ghost || !ghost.activeSelf );
			if ( list.Count >= MaxSpawns )
				return Nope( guy, "too many spawns", 3 );

			__state = Stopwatch.GetTimestamp();
			return true;
		}

		static void Postfix( GameObject __result, long __state, bool __runOriginal )
		{
			if ( !__runOriginal || __state == 0 )
				return;
			Nuh.Charge( lastSender, Secs( __state ) );
			if ( !__result )
				return;
			spawned[lastSender].Add( __result );
			if ( newRig && __result.TryGetComponent<PhotonView>( out var view ) )
				rigs[lastSender] = view;
		}

		static Exception Finalizer( Exception __exception ) => Nuh.Eat( __exception, "spawn failed" );
	}

	[HarmonyPatch( typeof( PhotonNetwork ), nameof( PhotonNetwork.ExecuteRpc ), typeof( Hashtable ), typeof( Player ) )]
	static class SillyNumbers
	{
		[HarmonyPriority( Priority.Low )]
		static bool Prefix( Hashtable rpcData, Player sender, bool __runOriginal )
		{
			if ( !__runOriginal )
				return false;
			if ( sender == null || sender.IsLocal || rpcData?[PhotonNetwork.keyByteFour] is not object[] args )
				return true;
			uint mask = 0;
			var list = PhotonNetwork.PhotonServerSettings.RpcList;
			if ( rpcData[PhotonNetwork.keyByteFive] is byte slot && slot < list.Count && list[slot] is string name )
				velArgs.TryGetValue( name, out mask );
			for ( var i = 0; i < args.Length; i++ )
				if ( !Normal( args[i], i < 32 && ( mask & ( 1u << i ) ) != 0 ? Fast : Far ) )
					return Nope( sender.ActorNumber, "bad numbers in rpc", 5 );
			return true;
		}

		static bool Normal( object o, float max )
		{
			switch ( o )
			{
				case Vector3 v: return Nuh.Sane( v, max );
				case Quaternion q: return Nuh.Sane( q );
				case float f: return float.IsFinite( f );
				case double d: return double.IsFinite( d );
				case Vector2 p: return Nuh.Sane( p.x, max ) && Nuh.Sane( p.y, max );
				case Vector3[] vs:
					if ( vs.Length > 4096 )
						return false;
					foreach ( var v in vs )
						if ( !Nuh.Sane( v, max ) )
							return false;
					break;
			}
			return true;
		}
	}

	static bool SizeOk(PhotonMessageInfo info, Array arr, int max) =>
		!Remote(info, out var id) || (arr?.Length ?? 0) <= max || Nope(id, "too much at once", 5);

	static bool LongStr(object[] arr)
	{
		foreach (var o in arr)
			if (o is string { Length: > 128 })
				return true;
		return false;
	}

	[HarmonyPatch(typeof(CrittersManager))]
	static class Critters
	{
		[HarmonyPrefix, HarmonyPatch(nameof(CrittersManager.RemoteUpdatePlayerCrittersActorData))]
		[HarmonyPriority(Priority.First)]
		static bool Moving(object[] data, PhotonMessageInfo info) => SizeOk(info, data, 8192);

		[HarmonyPrefix, HarmonyPatch(nameof(CrittersManager.RemoteUpdateCritterData))]
		[HarmonyPriority(Priority.First)]
		static bool CatchUp(CrittersManager __instance, object[] data, PhotonMessageInfo info)
		{
			if (!Remote(info, out var id))
				return true;
			var rate = 2 / Math.Max(0.02f, __instance.actorsInitializationCallCooldown);
			if (!Nuh.OkQuiet(id, "critter sync", rate, 40) || data == null)
				return false;
			if (data.Length > 24 * Math.Clamp(__instance.actorsPerInitializationCall, 5, 340))
				return Nope(id, "too much at once", 5);
			return !LongStr(data) || Nope(id, "critter string too long");
		}

		[HarmonyPrefix, HarmonyPatch("RemoteSpawnCreature")]
		[HarmonyPriority(Priority.First)]
		static bool Spawn(object[] spawnData, PhotonMessageInfo info)
		{
			if (!Remote(info, out var id))
				return true;
			if (!Nuh.OkQuiet(id, "critter spawn", 60, 180))
				return false;
			return spawnData is { Length: 2 } && spawnData[0] is not string { Length: > 128 }
				|| Nope(id, "bad critter spawn", 5);
		}
	}

	[HarmonyPatch( typeof( GameAgentManager ) )]
	static class Npcs
	{
		[HarmonyPatch( nameof( GameAgentManager.ApplyDestinationRPC ) )]
		[HarmonyPatch( nameof( GameAgentManager.ApplyStateRPC ) )]
		[HarmonyPatch( nameof( GameAgentManager.ApplyBehaviorRPC ) )]
		[HarmonyPriority( Priority.First )]
		static bool Prefix( int[] netEntityId, Array __1, PhotonMessageInfo info ) =>
			SizeOk( info, netEntityId, 1024 ) && SizeOk( info, __1, 1024 );
	}

	static int Grab(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b.Slice(at));

	static int3 Three(ReadOnlySpan<byte> b, int at) => new(Grab(b, at), Grab(b, at + 4), Grab(b, at + 8));

	static Chunk FindChunk(int worldId, int3 id, out VoxelWorld world) =>
		VoxelManager._worlds.TryGetValue(worldId, out world) && world && world.TryGetChunk(id, out var c)
			? c : null;

	[HarmonyPatch( typeof( VoxelManager ), nameof( VoxelManager.OnStartChunkReceived ) )]
	static class ChunkHello
	{
		static bool Prefix( int worldId, int3 chunkId, int hash, int size, out bool __state )
		{
			__state = false;
			if ( size is < 0 or > MaxBytes || hash != ( worldId ^ chunkId.GetHashCode() ) )
				return false;
			if ( size == 0 )
				return true;
			var chunk = size < 56 ? null : FindChunk( worldId, chunkId, out _ );
			if ( chunk == null )
				return false;
			var dims = chunk.Dimensions;
			if ( size > 4096L + 2L * dims.x * dims.y * dims.z )
				return false;
			var q = VoxelManager._localInitQueue.chunks;
			if ( q.Count >= 16 )
				q.RemoveAt( 0 );
			return __state = true;
		}

		static void Postfix( int worldId, int3 chunkId, bool __state, bool __runOriginal )
		{
			if ( !__runOriginal || !__state )
				return;
			var q = VoxelManager._localInitQueue.chunks;
			if ( q.Count == 0 || q[^1].serializedChunkState is not byte[] buf )
				return;
			pendingRoom = PhotonNetwork.CurrentRoom;
			pending.Add( buf, new Spot { World = worldId, Id = chunkId } );
		}
	}

	[HarmonyPatch( typeof( ChunkIO ), "DeserializeChunk" )]
	static class ChunkSniff
	{
		static bool Prefix( ref byte[] data )
		{
			if ( data == null )
				return false;
			var known = pending.TryGetValue( data, out var spot );
			if ( known )
				pending.Remove( data );

			ReadOnlySpan<byte> b = data;
			if ( b.Length is < 8 or > MaxBytes )
				return false;
			if ( Grab( b, 0 ) != 1448040524 || Grab( b, 4 ) != 5 )
				return true;
			if ( b.Length < 56 )
				return false;

			var id = Three( b, 12 );
			var size = Three( b, 24 );
			var dims = Three( b, 36 );
			if ( known && ( spot.World != Grab( b, 8 ) || !spot.Id.Equals( id ) ) )
				return false;
			var chunk = FindChunk( Grab( b, 8 ), id, out var world );
			if ( chunk == null || !size.Equals( chunk.Size ) || !dims.Equals( chunk.Dimensions ) )
				return false;
			if ( size.x < 1 || size.x != size.y || size.y != size.z || dims.x is < 1 or > 256
				|| dims.x != dims.y || dims.y != dims.z || dims.x - size.x is < 1 or > 2 )
				return false;

			var count = dims.x * dims.y * dims.z;
			var at = 48;
			for ( var i = 0; i < 2; i++ )
			{
				if ( b.Length - at < 4 )
					return false;
				var len = Grab( b, at );
				at += 4;
				if ( len <= 0 || len > b.Length - at )
					return false;
				var flat = Utils.LZ4TryUnpickle( b.Slice( at, len ).ToArray(), count, count, out var got ) ? got : null;
				if ( flat?.Length != count )
					return false;
				at += len;
			}
			if ( at != b.Length )
				return false;

			if ( !world.chunkJobs.TryGetValue( id, out var job ) || job == null )
				return true;
			job.Complete();
			world.chunkJobs.Remove( id );
			if ( job.Chunks is { Count: > 1 } group )
				group.Remove( chunk );
			return true;
		}

		static Exception Finalizer( Exception __exception )
		{
			return Nuh.Eat( __exception, "chunk read failed" );
		}
	}

	static int PieceLimit( BuilderTable t ) =>
		t.maxResources is { Length: > 0 } r && r[0] > MaxPieces - 1024
			? Math.Min( r[0], MaxWalk - 1024 ) + 1024 : MaxPieces;

	static int Rows( ref ReadOnlySpan<byte> b, int wide, int max, int stateAt = -1 )
	{
		if ( b.Length < 4 )
			return -1;
		var n = BinaryPrimitives.ReadInt32LittleEndian( b );
		b = b.Slice( 4 );
		if ( n < 0 || n > max || n > b.Length / wide )
			return -1;
		for ( var i = 0; i < n; i++ )
		{
			if ( b.Length < wide )
				return -1;
			var size = wide;
			if ( stateAt >= 0 && b[stateAt] == (byte)BuilderPiece.State.AttachedAndPlaced )
				size += 5;
			else if ( stateAt >= 0 && b[stateAt] == (byte)BuilderPiece.State.OnConveyor )
				size += 4;
			if ( size > b.Length )
				return -1;
			b = b.Slice( size );
		}
		return n;
	}

	static bool TableOk( byte[] data, int length, int max, bool canEdit )
	{
		if ( data == null || length < 0 || length > data.Length )
			return false;
		var b = new ReadOnlySpan<byte>( data, 0, length );
		int loose;
		if ( Rows( ref b, 4, MaxWalk ) < 0 || Rows( ref b, 4, MaxWalk ) < 0
			|| ( loose = Rows( ref b, 30, max, 8 ) ) < 0 || Rows( ref b, 34, max - loose, 20 ) < 0 )
			return false;
		if ( canEdit )
			return Rows( ref b, 8, 1024 ) >= 0 && Rows( ref b, 16, 65536 ) >= 0;
		if ( b.Length < 8 )
			return false;
		foreach ( var c in b.Slice( 0, 8 ) )
			if ( c > 127 )
				return false;
		b = b.Slice( 8 );
		return Rows( ref b, 16, 65536 ) >= 0;
	}

	[HarmonyPatch( typeof( BuilderTable ), nameof( BuilderTable.DeserializeTableState ) )]
	static class TableLoad
	{
		static bool Prefix( BuilderTable __instance, byte[] bytes, int numBytes, out long __state )
		{
			__state = 0;
			if ( numBytes <= 0 )
				return true;
			try
			{
				__state = Stopwatch.GetTimestamp();
				var net = __instance.builderNetworking;
				var len = net ? net.GetLocalTableInit().totalSerializedBytes : bytes?.Length ?? 0;
				if ( TableOk( bytes, len, PieceLimit( __instance ), __instance.isTableMutable ) )
					return true;
				__instance.SetTableState( TableState.BadData );
			}
			catch ( Exception e )
			{
				Nuh.Eat( e, "table load failed" );
			}
			return false;
		}

		static Exception Finalizer( Exception __exception, long __state )
		{
			if ( __state != 0 && PhotonNetwork.MasterClient is Player master )
				Nuh.Charge( master.ActorNumber, Secs( __state ) );
			return __exception;
		}
	}

	[HarmonyPatch( typeof( BuilderTable ), "ExecuteBuildCommand" )]
	static class BuildOops
	{
		static Exception Finalizer( Exception __exception, BuilderTable __instance )
		{
			if ( __exception == null || __instance.GetTableState() != TableState.ExecuteQueuedCommands )
				return __exception;
			return Nuh.Eat( __exception, "build cmd failed" );
		}
	}

	[HarmonyPatch(typeof(BuilderTable))]
	static class TableFull
	{
		static bool Boss() => !PhotonNetwork.InRoom || PhotonNetwork.IsMasterClient;

		[HarmonyPrefix, HarmonyPatch(nameof(BuilderTable.ExecutePieceCreated))]
		[HarmonyPatch(nameof(BuilderTable.ExecuteArmShelfCreated))]
		static bool Pieces(BuilderTable __instance) =>
			Boss() || __instance.pieces is not { Count: var n } || n < PieceLimit(__instance);

		[HarmonyPrefix, HarmonyPatch(nameof(BuilderTable.AddQueuedCommand))]
		static bool Queued(BuilderTable __instance) =>
			Boss() || __instance.queuedBuildCommands is not { Count: >= 8192 };

		[HarmonyPrefix, HarmonyPatch(nameof(BuilderTable.AddRollbackBufferedCommand))]
		static bool Undo(BuilderTable __instance) =>
			Boss() || __instance.rollBackBufferedCommands is not { Count: >= 8192 };
	}

	[HarmonyPatch( typeof( BuilderPiece ), nameof( BuilderPiece.SetParentPiece ) )]
	static class Stack
	{
		static bool Prefix( BuilderPiece __instance, BuilderPiece newParentPiece )
		{
			if ( !newParentPiece || !PhotonNetwork.InRoom || PhotonNetwork.OfflineMode )
				return true;
			var above = 0;
			for ( var p = newParentPiece; p; p = p.parentPiece )
				if ( p == __instance || ++above >= MaxDepth )
					return false;
			if ( inRpc == 0 )
			{
				var table = __instance.GetTable();
				if ( table && table.GetTableState() == TableState.Ready )
					return true;
			}

			var piece = __instance;
			var depth = above + 1;
			for ( var steps = 0; ++steps <= MaxWalk && depth <= MaxDepth; )
			{
				if ( piece.firstChildPiece )
				{
					piece = piece.firstChildPiece;
					depth++;
					continue;
				}
				while ( piece != __instance && !piece.nextSiblingPiece )
				{
					piece = piece.parentPiece;
					if ( !piece || --depth <= above )
						return false;
				}
				if ( piece == __instance )
					return true;
				piece = piece.nextSiblingPiece;
			}
			return false;
		}
	}

	[HarmonyPatch( typeof( Net ), nameof( Net.SendTableDataRPC ) )]
	static class TableBits
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( Net __instance, int numBytes, byte[] bytes, PhotonMessageInfo info )
		{
			if ( info.Sender?.IsLocal == true )
				return true;
			if ( info.Sender?.IsMasterClient != true || Nuh.Cooked( info.Sender.ActorNumber ) )
				return false;
			var table = __instance.GetTable();
			if ( !table )
				return false;
			var state = table.GetTableState();
			if ( state != TableState.ReceivingInitialBuild && state != TableState.ReceivingMasterResync )
				return false;
			var start = __instance.GetLocalTableInit();
			return bytes is { Length: <= 1000 } && numBytes > 0 && numBytes <= bytes.Length
				&& numBytes == Math.Min( start.totalSerializedBytes - start.numSerializedBytes, 1000 );
		}
	}

	static readonly Dictionary<MethodBase, (string Name, float Rate, float Burst, bool Asks)> limits = new();

	static MethodBase Limit( string name, float rate = 80, float burst = 200, bool asks = false )
	{
		var m = AccessTools.Method( typeof( Net ), name );
		limits[m] = ( "blocks " + name, rate, burst, asks );
		return m;
	}

	static bool Enter( MethodBase m, PhotonMessageInfo info, out bool __state )
	{
		__state = false;
		if ( info.Sender == null )
			return false;
		var id = info.Sender.ActorNumber;
		if ( Nuh.IsMe( id ) )
			return true;
		var l = limits[m];
		if ( !Nuh.OkQuiet( id, l.Name, l.Rate, l.Burst ) )
			return false;
		inRpc++;
		return __state = true;
	}

	static bool SameGuy( MethodBase m, Player them, PhotonMessageInfo info, bool theirs )
	{
		if ( !theirs )
			return true;
		if ( them == null )
			return false;
		return !limits[m].Asks || them.ActorNumber == info.Sender.ActorNumber
			|| Nope( info.Sender.ActorNumber, "block request for someone else", 5 );
	}

	static void Leave( ref bool __state )
	{
		if ( !__state ) return;
		__state = false;
		inRpc--;
	}

	[HarmonyPatch]
	static class BlockCalls
	{
		static MethodBase[] TargetMethods() => new[]
		{
			Limit( nameof( Net.RequestShelfSelectionRPC ), 5, 15 ),
			Limit( nameof( Net.RequestFunctionalPieceStateChangeRPC ), 15, 40 ),
			Limit( nameof( Net.PieceEnteredDropZoneRPC ) ),
			Limit( nameof( Net.FunctionalPieceStateChangeRPC ) ),
			Limit( nameof( Net.ArmShelfCreatedRPC ) ),
			Limit( nameof( Net.ShelfSelectionChangedRPC ) ),
			Limit( nameof( Net.PlotClaimedRPC ) ),
			Limit( nameof( Net.RequestFailedRPC ) ),
			Limit( nameof( Net.PieceDestroyedRPC ), 150, 400 ),
			Limit( nameof( Net.PieceCreatedByShelfRPC ), 150, 400 ),
			Limit( nameof( Net.RequestBlocksTerminalControlRPC ), 2, 6 ),
			Limit( nameof( Net.SetBlocksTerminalDriverRPC ), 30, 60 ),
			Limit( nameof( Net.StartBuildTableRPC ), 4, 12 ),
		};

		[HarmonyPriority( Priority.First )]
		static bool Prefix( MethodBase __originalMethod, PhotonMessageInfo info, out bool __state ) =>
			Enter( __originalMethod, info, out __state );

		static void Finalizer( ref bool __state ) => Leave( ref __state );
	}

	[HarmonyPatch]
	static class WalkIn
	{
		static MethodBase[] TargetMethods() => new[] { Limit( nameof( Net.PlayerEnterBuilderRPC ), 0.33f, 8, true ) };

		[HarmonyPriority( Priority.First )]
		static bool Prefix( Player player, PhotonMessageInfo info, MethodBase __originalMethod, out bool __state ) =>
			Enter( __originalMethod, info, out __state ) && SameGuy( __originalMethod, player, info, __state );

		static void Finalizer( ref bool __state ) => Leave( ref __state );
	}

	[HarmonyPatch]
	static class PutDown
	{
		static MethodBase[] TargetMethods() => new[]
		{
			Limit( nameof( Net.RequestPlacePieceRPC ), 15, 40, true ),
			Limit( nameof( Net.PiecePlacedRPC ) )
		};

		[HarmonyPriority( Priority.First )]
		static bool Prefix( Player placedByPlayer, PhotonMessageInfo info, MethodBase __originalMethod,
			out bool __state ) =>
			Enter( __originalMethod, info, out __state )
			&& SameGuy( __originalMethod, placedByPlayer, info, __state );

		static void Finalizer( ref bool __state ) => Leave( ref __state );
	}

	[HarmonyPatch]
	static class PickUp
	{
		static MethodBase[] TargetMethods() => new[]
		{
			Limit( nameof( Net.RequestGrabPieceRPC ), 15, 40, true ),
			Limit( nameof( Net.PieceGrabbedRPC ) )
		};

		[HarmonyPriority( Priority.First )]
		static bool Prefix( Player grabbedByPlayer, PhotonMessageInfo info, MethodBase __originalMethod,
			out bool __state ) =>
			Enter( __originalMethod, info, out __state )
			&& SameGuy( __originalMethod, grabbedByPlayer, info, __state );

		static void Finalizer( ref bool __state )
		{
			if ( !__state )
				return;
			__state = false;
			inRpc--;
		}
	}

	[HarmonyPatch]
	static class LetGo
	{
		static MethodBase[] TargetMethods() => new[]
		{
			Limit( nameof( Net.RequestDropPieceRPC ), 15, 40, true ),
			Limit( nameof( Net.PieceDroppedRPC ) )
		};

		[HarmonyPriority( Priority.First )]
		static bool Prefix( Player droppedByPlayer, PhotonMessageInfo info, MethodBase __originalMethod,
			out bool __state ) =>
			Enter( __originalMethod, info, out __state )
			&& SameGuy( __originalMethod, droppedByPlayer, info, __state );

		static void Finalizer( ref bool __state ) => Leave( ref __state );
	}

	[HarmonyPatch]
	static class MapAsk
	{
		static MethodBase[] TargetMethods() => new[] { Limit( nameof( Net.LoadSharedBlocksMapRPC ), 0.2f, 3 ) };

		[HarmonyPriority( Priority.First )]
		static bool Prefix( string mapID, PhotonMessageInfo info, MethodBase __originalMethod, out bool __state )
		{
			if ( !Enter( __originalMethod, info, out __state ) )
				return false;
			if ( !__state || mapID is { Length: 8 } )
				return true;
			return Nope( info.Sender.ActorNumber, "bad map id", mapID?.Length > 8 ? 4 : 0 );
		}

		static void Finalizer( ref bool __state ) => Leave( ref __state );
	}

	[HarmonyPatch]
	static class MapNews
	{
		static MethodBase[] TargetMethods() => new[] { Limit( nameof( Net.SharedTableEventRPC ), 15, 30 ) };

		[HarmonyPriority( Priority.First )]
		static bool Prefix( byte eventType, string mapID, PhotonMessageInfo info, MethodBase __originalMethod,
			out bool __state )
		{
			if ( !Enter( __originalMethod, info, out __state ) )
				return false;
			if ( !__state )
				return true;
			if ( !info.Sender.IsMasterClient )
				return false;
			return eventType < 3 && mapID is { Length: <= 8 } || Nope( info.Sender.ActorNumber, "bad map event" );
		}

		static void Finalizer( ref bool __state ) => Leave( ref __state );
	}
}

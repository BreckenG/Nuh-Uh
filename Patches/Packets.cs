using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using ExitGames.Client.Photon;
using UnityEngine;
using Hashtable = ExitGames.Client.Photon.Hashtable;
using T16 = ExitGames.Client.Photon.Protocol16.GpType;
using T18 = ExitGames.Client.Photon.Protocol18.GpType;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace NuhUh;

public static class Packets
{
	const int MaxDepth = 12;
	const int LavaLen = 25;

	static readonly string[] Tags = new string[256];
	static readonly int[] Sizes = new int[256];
	static readonly Dictionary<(int, int), Feed> Feeds = new();
	static readonly List<Feed> Later = new();
	static readonly PhotonStream Tape = new( false, null );
	static Feed redo;
	static int redoActor;
	static double lastSecond;
	static int count;
	static int streak;
	static bool flooding;
	[ThreadStatic] static LoadBalancingClient pending;
	[ThreadStatic] static int pendingActor;
	[ThreadStatic] static byte pendingCode;

	public static bool Flood => flooding && streak >= 2 && Nuh.Now - lastSecond < 1;

	public static void Init()
	{
		for ( var i = 0; i < 256; i++ )
			Tags[i] = $"ev {i}";

		Sizes[67] = 4;
		Sizes[80] = 4;
		Sizes[73] = 24;
		Sizes[74] = 12;
		Sizes[86] = 12;
		Sizes[81] = 16;
		Sizes[87] = 8;
		Sizes[88] = 2;
		Sizes[89] = Marshal.SizeOf<VoxelAction>();
		Sizes[90] = Marshal.SizeOf<VoxelOperation>();
		Sizes[77] = Marshal.SizeOf<Voxels.VoxelManager.VoxelMineOperation>();

		Nuh.NewRoom += Reset;
		Reset();
	}

	static void Reset()
	{
		lastSecond = Nuh.Now;
		count = 0;
		streak = 0;
		flooding = false;
		Feeds.Clear();
		Later.Clear();
	}

	static bool Nah( int actor, string why, int weight )
	{
		Nuh.Nah( actor, why, weight );
		return false;
	}

	static bool FromServer( int code ) => code is >= 223 and < EventCode.PropertiesChanged;

	static bool CountAll()
	{
		var now = Nuh.Now;
		if (now - lastSecond >= 1)
		{
			streak = flooding && now - lastSecond < 2 ? Math.Min(streak + 1, 2) : 0;
			lastSecond = now;
			count = 0;
			flooding = false;
		}

		if (++count <= 4000)
			return true;
		flooding = true;
		return Nah(0, "packet flood", 0);
	}

	internal static bool ThouShallPass( int actor, byte code, int size )
	{
		RefDoSmth.Count( actor );
		var room = PhotonNetwork.CurrentRoom;

		if ( code is EventCode.Join or EventCode.Leave )
		{
			if ( Nuh.IsMe( actor ) || Nuh.OkQuiet( actor, "joins", 0.2f, 6 ) )
				return true;
			var p = room?.GetPlayer( actor );
			if ( code == EventCode.Leave && ( p != null || actor == room?.MasterClientId ) )
				return true;
			if ( code == EventCode.Join && room != null && ( p == null || p.IsInactive ) )
				return true;
			return Nah( actor, "join/leave spam", 1 );
		}

		if ( code == PunEvent.DestroyPlayer )
			return Nah( actor, "tried deleting a player", actor <= 0 || actor == room?.MasterClientId ? 0 : 10 );

		var moving = code is PunEvent.SendSerialize or PunEvent.SendSerializeReliable;
		if ( moving && ( actor <= 0 || room?.GetPlayer( actor ) is not { IsInactive: false } ) )
			return false;
		if ( actor <= 0 )
			return FromServer( code ) || CountAll();
		if ( Nuh.Cooked( actor ) )
			return moving && size <= 16384 && Nuh.OkMove( actor, "cooked moves", 240, 480 ) && CountAll();

		var (rate, burst) = code switch
		{
			PunEvent.SendSerialize or PunEvent.SendSerializeReliable => (480, 960),
			PunEvent.RPC or 3 => (320, 640),
			PunEvent.Instantiation or PunEvent.Destroy => (64, 256),
			PunEvent.CloseConnection => (8, 24),
			EventCode.PropertiesChanged => (48, 128),
			199 => (1, 4),
			52 or 53 => (6, 16),
			180 => (50, 100),
			_ => (160, 320)
		};

		return Nuh.Ok( actor, Tags[code], rate, burst ) && Nuh.Ok( actor, "all packets", 1000, 2000 ) &&
			( size <= 16384 || Nuh.Ok( actor, "big packets", 48, 96 ) ) &&
			( size <= 65536 || Nuh.Ok( actor, "giant packets", 12, 24 ) ) && CountAll();
	}

	[HarmonyPatch]
	static class Listeners
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			yield return AccessTools.Method( typeof( PhotonNetwork ), nameof( PhotonNetwork.OnEvent ) );
			yield return AccessTools.Method( typeof( PhotonNetwork ), nameof( PhotonNetwork.OnSerializeRead ) );
			yield return AccessTools.Method( typeof( LoadBalancingClient ), nameof( LoadBalancingClient.OnEvent ) );
			yield return AccessTools.Method( typeof( LoadBalancingClient ), "OnOperationResponse" );
			yield return AccessTools.Method( typeof( PUNCallbackNotifier ), nameof( PUNCallbackNotifier.OnEvent ) );
			yield return AccessTools.Method( typeof( PhotonEvent ), nameof( PhotonEvent.StaticOnEvent ) );
			yield return AccessTools.Method( typeof( PhotonSignal ), nameof( PhotonSignal._EventHandle ) );
			yield return AccessTools.Method( typeof( PaperPlaneThrowable ), "OnPhotonEvent" );
			yield return AccessTools.Method( typeof( CoconutMystic ), "OnPhotonEvent" );
			yield return AccessTools.Method( typeof( LuauVm ), nameof( LuauVm.OnEvent ) );
			yield return AccessTools.Method( typeof( GTSignalRelay ), "Photon.Realtime.IOnEventCallback.OnEvent" );
		}

		static Exception Finalizer( Exception __exception )
		{
			return Nuh.Eat( __exception, "event listener" );
		}
	}

	[HarmonyPatch( typeof( LoadBalancingClient ), "OnEvent" )]
	static class Door
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( LoadBalancingClient __instance, EventData __0 )
		{
			var actor = __0.Sender;
			if ( actor > 0 && actor == __instance.LocalPlayer.ActorNumber )
				return true;

			var game = ReferenceEquals( __instance, PhotonNetwork.NetworkingClient );
			var code = __0.Code;
			var room = __instance.CurrentRoom;
			if ( game )
			{
				var seen = ReferenceEquals( __instance, pending ) && pendingActor == actor && pendingCode == code;
				pending = null;
				if ( !seen && !ThouShallPass( actor, code, 0 ) )
					return false;
			}

			if ( !Outer( __0 ) || game && !Body( code, __0.CustomData, actor ) )
				return Nah( game ? actor : 0, "bad packet", 3 );
			if ( !game )
				return true;
			if ( code == 180 && ServerOnly( (string)( (object[])__0.CustomData )[0] ) )
				return Nah( actor, "fake map event", 5 );
			if ( code == 180 && Bailed( (object[])__0.CustomData, actor ) )
				return Nah( actor, "fake map leave", 3 );
			if ( code == EventCode.PropertiesChanged && actor > 0 && __0[253] is int who && who > 0 && who != actor )
				return Nah( actor, "set someone elses props", 3 );
			if ( code != PunEvent.Destroy || CanDelete( actor, (int)( (Hashtable)__0.CustomData )[0], room ) )
				return true;
			return Nah( actor, "deleted someone elses view", 5 );
		}

		static bool CanDelete( int actor, int id, Room room )
		{
			var view = PhotonNetwork.GetPhotonView( id );
			if ( view == null || !view.isRuntimeInstantiated )
				return true;
			if ( actor <= 0 || view.IsMine || view.AmOwner )
				return false;
			if ( actor == view.ControllerActorNr || actor == view.OwnerActorNr || actor == view.CreatorActorNr )
				return true;
			if ( actor != room?.MasterClientId )
				return false;
			return !view.IsOwnerActive || room.GetPlayer( view.OwnerActorNr ) == null;
		}

		static bool Outer( EventData ev ) => ev.Code switch
		{
			EventCode.PropertiesChanged => ev[251] is Hashtable { Count: <= 256 } t &&
				( !ev.Parameters.ContainsKey( 253 ) || ev[253] is int to && to >= 0 &&
					( to == 0 || !t.ContainsKey( to ) || t[to] is Hashtable ) ),
			EventCode.Join => ev[249] is null or Hashtable && ev[252] is null or int[],
			EventCode.Leave => ev[233] is null or bool && ev[203] is null or int,
			EventCode.GameList or EventCode.GameListUpdate => ev[222] is Hashtable,
			EventCode.AppStats => ev[229] is int && ev[228] is int && ev[227] is int,
			EventCode.LobbyStats => ev[213] is string[] names && ev[229] is int[] players &&
				players.Length >= names.Length && ev[228] is int[] rooms && rooms.Length >= names.Length &&
				( ev[212] is byte[] types && types.Length >= names.Length ||
					ev[212] is ByteArraySlice slice && slice.Count >= names.Length ),
			_ => true
		};

		static bool Body( byte code, object data, int actor )
		{
			var a = data as object[];
			var h = data as Hashtable;
			return code switch
			{
				PunEvent.RPC => h is { Count: <= 6 } && h[0] is int && h[2] is int &&
					( !h.ContainsKey( 1 ) || h[1] is short ) &&
					( h[5] is byte || !h.ContainsKey( 5 ) && h[3] is string { Length: > 0 and <= 256 } ) &&
					( h[4] == null || h[4] is object[] { Length: <= 128 } ),
				PunEvent.SendSerialize or PunEvent.SendSerializeReliable => Moves( a ),
				PunEvent.Instantiation => h is { Count: <= 9 } && h[0] is string { Length: > 0 and <= 512 } &&
					h[6] is int && h[7] is int root && root > 0 &&
					( !h.ContainsKey( 1 ) || h[1] is Vector3 ) && ( !h.ContainsKey( 2 ) || h[2] is Quaternion ) &&
					( !h.ContainsKey( 3 ) || h[3] is byte ) &&
					( !h.ContainsKey( 4 ) || h[4] is int[] { Length: > 0 and <= 256 } ids && ids[0] == root ) &&
					h[5] is null or object[] && ( !h.ContainsKey( 8 ) || h[8] is byte ),
				PunEvent.Destroy => h is { Count: <= 4 } && h[0] is int id && id > 0,
				PunEvent.CloseConnection or 53 or 199 => data == null,
				PunEvent.OwnershipRequest or PunEvent.OwnershipTransfer => data is int[] { Length: 2 },
				PunEvent.OwnershipUpdate => data is int[] pairs && pairs.Length % 2 == 0,
				3 => a is { Length: 2 or 3 } && a[0] is int && a[1] is byte &&
					( a.Length == 2 || a[2] is null or object[] ),
				52 => actor <= 0 ? a is { Length: 3 } : a is { Length: 1 } && a[0] is bool,
				176 => a is { Length: >= 1 and <= 21 } && a[0] is int,
				177 => a is { Length: >= 2 and <= 32 } && a[0] is int && a[1] is int,
				180 => LuaArgs( a ),
				186 => a is { Length: >= 2 and <= 128 } && a[0] is int && a[1] is double,
				_ => true
			};
		}

		static bool ServerOnly( string tag ) => tag is "playerHit" or "taggedByAI" or "touchedPlayer" or
			"taggedByEnvironment" or "entityGrabbed" or "entityReleased" or "entityDestroyed" or "agentDestroyed";

		static bool Bailed( object[] a, int actor )
		{
			if ((string)a[0] != "leaveGame")
				return false;
			for (var i = 1; i < a.Length; i++)
			{
				if (a[i] is Player p && p.ActorNumber != actor)
					return true;
				if ( a[i] is double d && d == Math.Floor( d ) && d is >= int.MinValue and <= int.MaxValue &&
					(int)d != actor )
					return true;
			}
			return false;
		}

		static bool LuaArgs( object[] a )
		{
			if ( a is not { Length: >= 1 and <= 20 } || a[0] is not string { Length: <= 30 } )
				return false;
			for ( var i = 1; i < a.Length; i++ )
				if ( a[i] is not ( null or bool or double or Vector3 or Quaternion or Player ) )
					return false;
			return true;
		}

		static bool Moves( object[] a )
		{
			if ( a == null || a.Length is < 3 or > 130 || a[0] is not int || a[1] is not ( null or byte ) )
				return false;
			for ( var i = 2; i < a.Length; i++ )
			{
				if ( a[i] is not object[] { Length: >= 4 and <= 2048 } v || v[0] is not ( int and > 0 ) )
					return false;
				if ( v[1] is not bool )
					return false;
				if ( v[2] == null )
					continue;
				if ( v[2] is not int[] { Length: <= 256 } idx )
					return false;
				var last = 2;
				foreach ( var x in idx )
				{
					if ( x <= last || x >= v.Length )
						return false;
					last = x;
				}
			}
			return true;
		}
	}
	[HarmonyPatch( typeof( LoadBalancingClient ), "OnOperationResponse" )]
	static class Reply
	{
		[HarmonyPriority(Priority.First)]
		static bool Prefix( OperationResponse __0 )
		{
			if ((__0.DebugMessage?.Length ?? 0) <= 16384 && Valid(__0))
				return true;
			return Nah(0, "bad server reply", 0);
		}

		static bool Valid( OperationResponse r )
		{
			var op = r.OperationCode;
			if (r.ReturnCode != 0 || op is not (OperationCode.JoinGame or OperationCode.JoinRandomGame) &&
				op is not (OperationCode.CreateGame or OperationCode.GetProperties))
				return true;
			if (r[248] is not (null or Hashtable { Count: <= 4096 }))
				return false;
			if (r[252] is not (null or int[] { Length: <= 256 }))
				return false;
			if (r[249] == null)
				return true;
			if (r[249] is not Hashtable { Count: <= 256 } players)
				return false;
			foreach (var kv in players)
				if (kv.Key is not int || kv.Value is not Hashtable { Count: <= 4096 })
					return false;
			return true;
		}
	}

	[HarmonyPatch( typeof( PhotonNetwork ), nameof( PhotonNetwork.OnSerializeRead ) )]
	static class ViewCheck
	{
		[HarmonyPriority(Priority.First)]
		static bool Prefix( object[] __0, Player __1, short __3 )
		{
			if (__1?.IsLocal == true)
				return true;
			var actor = __1?.ActorNumber ?? 0;
			if (actor <= 0 || __1.IsInactive || PhotonNetwork.CurrentRoom?.GetPlayer(actor) != __1)
				return false;
			if (__0 is not { Length: >= 4 } || __0[0] is not int id || id <= 0)
				return false;
			var view = PhotonNetwork.GetPhotonView(id);
			return view != null && (view.Prefix <= 0 || view.Prefix == __3);
		}
	}

	sealed class Feed
	{
		public PhotonView View;
		public int Prefix;
		public int Owner;
		public int Frame;
		public int Count;
		public int Tick;
		public int Strikes;
		public double LastTime;
		public object[] Lava;
		public object[] Held;
		public int Pos;
		public Room Room;
		public PhotonMessageInfo Info;
	}

	struct Turn
	{
		public Feed Feed;
		public int Actor;
		public int Frame;
		public int Tick;
		public long Start;
		public object[] Lava;
	}

	static Feed GetFeed( int actor, int key )
	{
		if ( !Feeds.TryGetValue( ( actor, key ), out var f ) )
			Feeds[( actor, key )] = f = new Feed();
		return f;
	}

	static bool Allowed( Feed f, int actor, int tick, object[] lava, bool onlyChanges, out Turn turn, out bool flood )
	{
		turn = default;
		flood = false;
		var frame = Time.frameCount;
		if ( f.Count > 0 )
		{
			var gap = unchecked( tick - f.Tick );
			var same = lava == null ? f.Tick != 0 || f.Frame == frame : f.Lava != null && Matches( f.Lava, lava );
			if ( !onlyChanges && ( gap < 0 || gap == 0 && same ) &&
				( Nuh.Now - f.LastTime < 10 || unchecked( f.Tick - PhotonNetwork.ServerTimestamp ) <= 1000 ) )
				return Nah( actor, "old moves", 0 );

			var max = Math.Max( 180, 2 * Math.Max( PhotonNetwork.SerializationRate, PhotonNetwork.SendRate ) );
			if ( f.Frame == frame && f.Count >= 2 && !Nuh.OkQuiet( actor, "moves same frame", max, 16 ) )
			{
				if ( ++f.Strikes < 32 ) {
					flood = true;
					return Nah( actor, "move flood", 0 );
				}
				f.Strikes = 0;
			}
		}
		turn = new Turn { Feed = f, Actor = actor, Frame = frame, Tick = tick, Lava = lava };
		turn.Start = lava == null ? Stopwatch.GetTimestamp() : 0;
		return true;
	}

	static bool Matches( object[] a, object[] b )
	{
		for ( var i = 1; i < LavaLen; i++ )
			if ( !Equals( a[i], b[i] ) )
				return false;
		return true;
	}

	static void Finish( Turn turn, bool ran )
	{
		var f = turn.Feed;
		if ( !ran || f == null )
			return;
		f.Count = f.Frame == turn.Frame ? f.Count + 1 : 1;
		f.Frame = turn.Frame;
		f.Tick = turn.Tick;
		f.Lava = turn.Lava;
		f.LastTime = Nuh.Now;
		if ( turn.Lava != null )
			return;
		f.Held = null;
		Nuh.Charge( turn.Actor, ( Stopwatch.GetTimestamp() - turn.Start ) / (double)Stopwatch.Frequency );
	}

	[HarmonyPatch( typeof( PhotonView ), "DeserializeView" )]
	static class ViewMoves
	{
		static bool Prefix( PhotonView __instance, PhotonStream __0, PhotonMessageInfo __1, bool __runOriginal,
			out Turn __state )
		{
			__state = default;
			if ( !__runOriginal )
				return false;
			if ( redo != null && ReferenceEquals( __instance, redo.Info.photonView ) )
			{
				__state = new Turn { Feed = redo, Actor = redoActor, Frame = Time.frameCount };
				__state.Tick = __1.SentServerTimestamp;
				__state.Start = Stopwatch.GetTimestamp();
				return true;
			}

			var p = __1.Sender;
			if ( p == null || Nuh.IsMe( p.ActorNumber ) || __0.IsWriting || __instance != __1.photonView )
				return true;

			var actor = p.ActorNumber;
			var f = GetFeed( actor, __instance.ViewID );
			if ( f.View != __instance || f.Prefix != __instance.Prefix || f.Owner != __instance.ControllerActorNr )
			{
				f.View = __instance;
				f.Prefix = __instance.Prefix;
				f.Owner = __instance.ControllerActorNr;
				f.Count = 0;
				f.Strikes = 0;
				f.Held = null;
			}

			var onlyChanges = __instance.Synchronization == ViewSynchronization.ReliableDeltaCompressed;
			if ( Allowed( f, actor, __1.SentServerTimestamp, null, onlyChanges, out __state, out var flood ) )
				return true;
			if ( !flood || __0.readData is not { } data )
				return false;

			if ( f.Held == null )
				Later.Add( f );
			f.Held = data;
			f.Pos = __0.currentItem;
			f.Room = PhotonNetwork.CurrentRoom;
			f.Info = __1;
			return false;
		}

		static void Postfix( Turn __state, bool __runOriginal ) => Finish( __state, __runOriginal );
	}

	[HarmonyPatch( typeof( PhotonHandler ), nameof( PhotonHandler.Dispatch ) )]
	static class CatchUp
	{
		static void Finalizer()
		{
			if ( Later.Count == 0 || redo != null )
				return;
			for ( var i = 0; i < Later.Count && PhotonNetwork.IsMessageQueueRunning; i++ )
				PlayBack( Later[i] );
			foreach ( var f in Later )
				f.Held = null;
			Later.Clear();
		}

		static void PlayBack( Feed f )
		{
			var data = f.Held;
			var view = f.Info.photonView;
			var p = f.Info.Sender;
			var room = f.Room;
			f.Held = null;
			if ( data == null || view == null || p == null )
				return;
			if ( room == null || !ReferenceEquals( room, PhotonNetwork.CurrentRoom ) || p.IsInactive || p.IsLocal ||
				!ReferenceEquals( room.GetPlayer( p.ActorNumber ), p ) )
				return;
			if ( view != f.View || view.Prefix != f.Prefix || PhotonNetwork.GetPhotonView( view.ViewID ) != view )
				return;
			if ( view.ControllerActorNr != f.Owner || view.Controller != p || f.Pos < 0 || f.Pos > data.Length )
				return;

			redo = f;
			redoActor = p.ActorNumber;
			try
			{
				Tape.SetReadStream( data, f.Pos );
				view.DeserializeView( Tape, f.Info );
			}
			catch ( Exception e ) {
				Nuh.Eat( e, "move replay" );
			}
			finally
			{
				redo = null;
				Tape.SetReadStream( null );
			}
		}
	}

	[HarmonyPatch( typeof( RoomSystem ), "OnEvent", typeof( byte ), typeof( object ), typeof( int ) )]
	static class LavaMoves
	{
		[HarmonyPriority( Priority.High )]
		static bool Prefix( byte __0, object __1, int __2, bool __runOriginal, out Turn __state )
		{
			__state = default;
			if ( !__runOriginal )
				return false;
			if ( __0 != 3 || Nuh.IsMe( __2 ) || __1 is not object[] { Length: >= 3 } e ||
				!AsInt( e[1], out var what ) || what != 12 || !AsInt( e[0], out var tick ) ||
				e[2] is not object[] { Length: >= LavaLen } d || d[0] is not byte zone ||
				d[1] is not byte state || state > 4 || d[2] is not double || d[3] is not float )
				return true;
			for ( var i = 4; i < LavaLen; i++ )
				if ( d[i] is not int )
					return true;
			if ( PhotonNetwork.CurrentRoom?.GetPlayer( __2 ) == null )
				return true;
			return Allowed( GetFeed( __2, -1 - zone ), __2, tick, d, false, out __state, out _ );
		}

		static void Postfix( Turn __state, bool __runOriginal )
		{
			Finish( __state, __runOriginal );
		}

		static bool AsInt( object o, out int v )
		{
			if ( o is string s )
				return int.TryParse( s, out v );
			var ok = o is null or int or byte or short or sbyte or ushort or char or bool ||
				o is uint u && u <= int.MaxValue || o is ulong ul && ul <= int.MaxValue ||
				o is long l && l is >= int.MinValue and <= int.MaxValue ||
				o is double dd && dd is >= -2147483648.5 and < 2147483647.5 ||
				o is float f && f >= -2147483648.5 && f < 2147483647.5;
			v = ok ? Convert.ToInt32( o ) : 0;
			return ok;
		}
	}

	[HarmonyPatch( typeof( PeerBase ), nameof( PeerBase.DeserializeMessageAndCallback ) )]
	static class Reader
	{
		static IEnumerable<CodeInstruction> Transpiler( IEnumerable<CodeInstruction> old )
		{
			var list = new List<CodeInstruction>( old );
			var at = list.FindIndex( x => x.opcode == OpCodes.Switch );
			var jumps = (Label[])list[at].operand;
			if ( list[at - 1].opcode != OpCodes.Sub || jumps.Length != 9 )
				throw new InvalidOperationException( "photon reader changed" );

			Array.Resize( ref jumps, 10 );
			jumps[9] = (Label)list[list.FindLastIndex( x => x.opcode == OpCodes.Ldc_I4_1 ) - 1].operand;
			list[at].operand = jumps;
			list.InsertRange( at, new CodeInstruction[]
			{
				new( OpCodes.Ldarg_0 ),
				new( OpCodes.Ldarg_1 ),
				new( OpCodes.Call, AccessTools.Method( typeof( Reader ), nameof( Sniff ) ) )
			} );
			return list;
		}

		static int Sniff( int slot, PeerBase peer, StreamBuffer stream )
		{
			pending = null;
			var kind = slot + 1;
			if ( kind is not ( 3 or 4 or 5 or 7 or 8 or 9 ) )
				return slot;
			var scan = new Scan( stream, peer.SerializationProtocol is Protocol18 );
			if ( scan.Check( kind, peer.Listener as LoadBalancingClient ) )
				return slot;
			if ( !scan.Blocked )
				Nuh.Nah( scan.Actor, "bad packet data", 3 );
			return 9;
		}

		static Exception Finalizer( Exception __exception, ref bool __result )
		{
			pending = null;
			if ( __exception == null )
				return null;
			__result = true;
			return Nuh.Eat( __exception, "photon reader" );
		}
	}

	struct Scan
	{
		readonly byte[] data;
		readonly int end;
		readonly bool newer;
		int pos;
		int maxList;
		int maxMap;
		int maxBytes;
		int maxLetters;
		int itemsLeft;
		int boxesLeft;
		public int Actor;
		public bool Blocked;

		public Scan( StreamBuffer s, bool modern )
		{
			this = default;
			data = s.GetBuffer();
			end = s.Length;
			pos = s.Position;
			newer = modern;
			Limits( true, 0 );
		}

		void Limits( bool server, int code )
		{
			maxList = server ? 16384 : 4096;
			maxMap = server ? 4096 : code == EventCode.PropertiesChanged ? 2048 : 512;
			maxBytes = server ? 1048576 : 262144;
			maxLetters = server ? 65536 : 16384;
			itemsLeft = server ? 65536 : 16384;
			boxesLeft = server ? 8192 : 512;
		}

		int Next() => pos < end ? data[pos++] : -1;

		bool Skip( int n )
		{
			if ((uint)n > (uint)(end - pos))
				return false;
			pos += n;
			return true;
		}

		int Short() => Skip(2) ? ReadInt16BigEndian(data.AsSpan(pos - 2)) : -1;
		int Int() => Skip(4) ? ReadInt32BigEndian(data.AsSpan(pos - 4)) : -1;

		bool Squished( int bits, out ulong v )
		{
			v = 0;
			for (var s = 0; s < bits && pos < end; s += 7)
			{
				var b = data[pos++];
				if (bits == 32 && s == 28 && b > 15 || s == 63 && b > 1)
					return false;
				v |= (ulong)(b & 127) << s;
				if (b < 128)
					return true;
			}
			return false;
		}

		int Count() => !newer ? Short() : Squished(32, out var n) && n <= int.MaxValue ? (int)n : -1;
		bool Items( int n ) => --boxesLeft >= 0 && (uint)n <= maxList && (itemsLeft -= n) >= 0;
		bool Blob( int n ) => --boxesLeft >= 0 && (uint)n <= maxBytes && Skip(n);

		double NumAt( int at, int w, bool big )
		{
			var s = data.AsSpan(at, w);
			if (w == 8)
				return BitConverter.Int64BitsToDouble(big ? ReadInt64BigEndian(s) : ReadInt64LittleEndian(s));
			return BitConverter.Int32BitsToSingle(big ? ReadInt32BigEndian(s) : ReadInt32LittleEndian(s));
		}

		bool Nums( int n, int w, bool big, double max = double.MaxValue )
		{
			for (var at = pos - n * w; at < pos; at += w)
				if (!(Math.Abs(NumAt(at, w, big)) <= max))
					return false;
			return true;
		}

		bool Text()
		{
			var n = Count();
			if ((uint)n > 65536 || !Skip(n))
				return false;
			var c = 0;
			for (var i = pos - n; i < pos; i++)
				c += (data[i] & 0xC0) == 0x80 ? 0 : data[i] >= 0xF0 ? 2 : 1;
			return c <= maxLetters;
		}

		public bool Check( int kind, LoadBalancingClient client )
		{
			if ( (uint)pos > (uint)end || end > data.Length )
				return false;
			var size = end - pos;
			if ( kind == 9 )
				return size <= 2097152;
			if ( kind == 8 )
				return size <= 2097152 && Value( Next(), 0 );

			var ev = kind == 4;
			var code = kind == 5 ? 0 : Next();
			if ( code < 0 || !ev && size > 2097152 )
				return false;
			var game = ev && client != null && ReferenceEquals( client, PhotonNetwork.NetworkingClient );
			var server = !ev || FromServer( code );
			if ( !server )
				Limits( false, code );
			var huge = size > ( server ? 2097152 : 524288 );
			if ( !ev && ( !Skip( 2 ) || !Value( Next(), 0 ) ) )
				return false;

			var n = newer ? Next() : Short();
			if ( (uint)n > 128 || n > ( end - pos ) / 2 )
				return false;
			Span<bool> seen = stackalloc bool[256];
			var actor = -1;

			for ( var i = 0; i < n; i++ )
			{
				var key = Next();
				var type = Next();
				if ( type < 0 || seen[key] )
					return false;
				seen[key] = true;
				if ( !ev || key != ParameterCode.ActorNr )
				{
					if ( huge || !Value( type, 0 ) )
						return false;
					continue;
				}

				if ( !WhoSent( type, out actor ) )
					return false;
				if ( actor > 0 && actor == client?.LocalPlayer.ActorNumber )
					return true;
				if ( !game )
					continue;
				Actor = actor;
				Blocked = !ThouShallPass( actor, (byte)code, size );
				if ( Blocked )
					return false;
			}

			if ( huge )
				return false;
			if ( server && ev && actor > 0 && ( size > 524288 || 65536 - itemsLeft > 16384 ) )
				return false;
			if ( !game )
				return true;

			if ( !seen[ParameterCode.ActorNr] )
			{
				Blocked = !ThouShallPass( actor, (byte)code, size );
				if ( Blocked )
					return false;
			}

			pending = client;
			pendingActor = actor;
			pendingCode = (byte)code;
			return true;
		}

		bool WhoSent( int t, out int actor )
		{
			actor = 0;
			var at = pos;
			if ( !newer ) {
				actor = Int();
				return t == (int)T16.Integer && pos == at + 4;
			}
			switch ( (T18)t )
			{
				case T18.IntZero:
					return true;
				case T18.Int1:
				case T18.Int1_:
					if ( !Skip( 1 ) )
						return false;
					actor = t == (int)T18.Int1 ? data[at] : -data[at];
					return true;
				case T18.Int2:
				case T18.Int2_:
					if ( !Skip( 2 ) )
						return false;
					actor = data[at] | data[at + 1] << 8;
					if ( t == (int)T18.Int2_ )
						actor = -actor;
					return true;
				case T18.CompressedInt:
					if ( !Squished( 32, out var z ) )
						return false;
					actor = (int)( z >> 1 ) ^ -(int)( z & 1 );
					return true;
			}
			return false;
		}

		bool Custom( int code )
		{
			var n = Count();
			if ( code < 0 || (uint)n > short.MaxValue || Sizes[code] != 0 && n != Sizes[code] || !Skip( n ) )
				return false;
			if ( !Protocol.CodeDict.ContainsKey( (byte)code ) )
				return false;
			return code is not ( 81 or 86 or 87 ) || Nums( n / 4, 4, true, code == 81 ? 2f : float.MaxValue );
		}

		bool Customs( int n )
		{
			var code = Next();
			if ( code < 0 || n > end - pos )
				return false;
			for ( var i = 0; i < n; i++ )
				if ( !Custom( code ) )
					return false;
			return true;
		}

		bool Each( int n, int depth, int type = -1 )
		{
			for ( var i = 0; i < n; i++ )
				if ( !Value( type < 0 ? Next() : type, depth ) )
					return false;
			return true;
		}

		bool Map( int depth, int k = 0, int v = 0 )
		{
			if ( depth > MaxDepth || --boxesLeft < 0 )
				return false;
			var n = Count();
			if ( (uint)n > maxMap || ( itemsLeft -= 2 * n ) < 0 )
				return false;
			for ( var i = 0; i < n; i++ )
				if ( !Value( k == 0 ? Next() : k, depth + 1 ) || !Value( v == 0 ? Next() : v, depth + 1 ) )
					return false;
			return true;
		}

		bool Dict( int depth, int many = -1 )
		{
			var key = Next();
			var val = Next();
			if ( val < 0 )
				return false;
			if ( newer )
			{
				var t = val;
				var lvl = depth;
				while (t == (int)T18.Dictionary)
					if (++lvl > MaxDepth || !Skip(1) || (t = Next()) < 0)
						return false;
				while (t == (int)T18.Array)
					if (++lvl > MaxDepth || (t = Next()) < 0)
						return false;
				if ( val == (int)T18.Array )
					val = 0;
			}
			else
			{
				if ( key is (int)T16.Array or (int)T16.Dictionary || val is (int)T16.Array or (int)T16.Dictionary )
					return false;
				if ( many < 0 && key == (int)T16.Null )
					key = 0;
				if ( many < 0 && val == (int)T16.Null )
					val = 0;
			}
			if ( many < 0 )
				return Map( depth, key, val );

			var n = newer ? Count() : many;
			if ( newer && !Items( n ) )
				return false;
			for ( var i = 0; i < n; i++ )
				if ( !Map( depth + 1, key, val ) )
					return false;
			return true;
		}

		bool Value( int t, int depth )
		{
			if ( t < 0 || depth > MaxDepth )
				return false;
			if ( !newer )
				return Old( (T16)t, depth );
			if ( t >= 128 && t <= 228 )
				return Custom( t - 128 );

			switch ( (T18)t )
			{
				case T18.BooleanFalse: case T18.BooleanTrue: case T18.ShortZero: case T18.IntZero:
				case T18.LongZero: case T18.FloatZero: case T18.DoubleZero: case T18.ByteZero: case T18.Null:
					return true;
				case T18.Boolean: case T18.Byte: case T18.Int1: case T18.Int1_: case T18.L1: case T18.L1_:
					return Skip( 1 );
				case T18.Short: case T18.Int2: case T18.Int2_: case T18.L2: case T18.L2_:
					return Skip( 2 );
				case T18.Float: return Skip( 4 ) && Nums( 1, 4, false );
				case T18.Double: return Skip( 8 ) && Nums( 1, 8, false );
				case T18.CompressedInt: return Squished( 32, out _ );
				case T18.CompressedLong: return Squished( 64, out _ );
				case T18.String: return Text();
				case T18.ByteArray: return Blob( Count() );
				case T18.Custom: return Custom( Next() );
				case T18.Hashtable: return Map( depth );
				case T18.Dictionary: return Dict( depth );
				case T18.DictionaryArray: return Dict( depth, 0 );
			}
			return Bunch( (T18)t, depth, Count() );
		}

		bool Bunch( T18 t, int depth, int n )
		{
			if ( !Items( n ) )
				return false;
			switch ( t )
			{
				case T18.BooleanArray: return Skip( ( n + 7 ) / 8 );
				case T18.ShortArray: return Skip( n * 2 );
				case T18.FloatArray: return Skip( n * 4 ) && Nums( n, 4, false );
				case T18.DoubleArray: return Skip( n * 8 ) && Nums( n, 8, false );
				case T18.CustomTypeArray: return Customs( n );
				case T18.Array:
				case T18.ObjectArray: return Each( n, depth + 1 );
				case T18.CompressedIntArray: return Each( n, depth, (int)T18.CompressedInt );
				case T18.CompressedLongArray: return Each( n, depth, (int)T18.CompressedLong );
				case T18.HashtableArray: return Each( n, depth + 1, (int)T18.Hashtable );
				case T18.StringArray: return Each( n, depth, newer ? (int)T18.String : (int)T16.String );
			}
			return false;
		}

		bool Old( T16 t, int depth )
		{
			switch ( t )
			{
				case T16.Null:
				case T16.Unknown: return true;
				case T16.Byte:
				case T16.Boolean: return Skip( 1 );
				case T16.Short: return Skip( 2 );
				case T16.Integer: return Skip( 4 );
				case T16.Long: return Skip( 8 );
				case T16.Float: return Skip( 4 ) && Nums( 1, 4, true );
				case T16.Double: return Skip( 8 ) && Nums( 1, 8, true );
				case T16.String: return Text();
				case T16.ByteArray: return Blob( Int() );
				case T16.IntegerArray:
					var len = Int();
					return Items( len ) && Skip( len * 4 );
				case T16.Custom: return Custom( Next() );
				case T16.Hashtable: return Map( depth );
				case T16.Dictionary: return Dict( depth );
				case T16.StringArray: return Bunch( T18.StringArray, depth, Short() );
				case T16.ObjectArray: return Bunch( T18.ObjectArray, depth, Short() );
				case T16.Array: break;
				default: return false;
			}

			var n = Short();
			var item = Next();
			if ( item < 0 )
				return false;
			if ( item == (int)T16.Byte )
				return Blob( n );
			if ( !Items( n ) )
				return false;
			if ( item == (int)T16.Custom )
				return Customs( n );
			if ( item == (int)T16.Dictionary )
				return Dict( depth, n );
			if ( item == (int)T16.Array && n == 0 )
				return false;
			return Each( n, depth + 1, item );
		}
	}
}

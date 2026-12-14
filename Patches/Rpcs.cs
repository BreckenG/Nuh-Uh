using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using ExitGames.Client.Photon;
using UnityEngine;
using GorillaTagScripts;
using System.Diagnostics;

namespace NuhUh;

public static class Rpcs
{
	[ThreadStatic] public static int Caller;

	enum Talkback { None, Capped, Quiet, Once, Blocks }

	struct Stash
	{
		public long Start;
		public int Prev;
		public int Actor;
	}

	class Ask
	{
		public Player Owner;
		public double At;
		public int Next;
		public int Total;
	}

	class Deets
	{
		public string Name;
		public string Bucket;
		public float Rate;
		public float Burst;
		public Talkback Reply;
		public List<Type[]> Sigs = new( 1 );
	}

	static readonly Dictionary<string, Deets> Info = new();
	static readonly string[] EvBuckets = Enumerable.Range( 0, 256 ).Select( i => "room ev " + i ).ToArray();
	static readonly (double At, Player Who, string What, int View)[] Replied =
		new (double, Player, string, int)[40];
	static readonly Dictionary<int, (Player Player, double Until)> Pending = new();
	static readonly Dictionary<GameEntityManager, Ask> Asks = new();
	static List<MethodInfo> rpcs;
	static int maxArgs;
	static int slot;
	static int errs;
	static double errsAt;
	static Room rideRoom;
	static Player rideBoss;
	static double rideAt;

	public static void Init()
	{
		Nuh.NewRoom += () => {
			Array.Clear( Replied, 0, Replied.Length );
			rideRoom = null;
			rideBoss = null;
			Pending.Clear();
			Asks.Clear();
			errs = 0;
		};
		foreach ( var m in GameRpcs() )
		{
			var types = m.GetParameters().Select( p => p.ParameterType ).ToArray();
			if ( types.Length > 0 && types[^1] == typeof( PhotonMessageInfo ) )
				Array.Resize( ref types, types.Length - 1 );
			InfoFor( m.Name ).Sigs.Add( types );
			maxArgs = Math.Max( maxArgs, types.Length );
			if ( !m.ContainsGenericParameters && m.GetMethodBody() != null )
				Nuh.Hook( m, "call:" + m.Name, finalizer: new HarmonyMethod( typeof( Rpcs ), nameof( Oops ) ) );
		}
	}

	internal static IReadOnlyList<MethodInfo> GameRpcs() => rpcs ??= AccessTools
		.GetTypesFromAssembly( typeof( VRRig ).Assembly ).Where( t => !t.IsInterface )
		.SelectMany( t => t.GetMethods( AccessTools.allDeclared ) )
		.Where( m => m.IsDefined( typeof( PunRPC ), false ) ).ToList();

	static Deets InfoFor( string name )
	{
		if ( Info.TryGetValue( name, out var got ) )
			return got;

		var (rate, burst, reply) = name switch
		{
			"OnHandTapRPC" or "RPC_PlayHandTap" or "RPC_PlaySelfOnlyInstrument" => (60f, 120f, Talkback.None),
			"RPC_PlayDrum" or "RPC_InitializeNoobMaterial" => (120f, 180f, Talkback.None),
			"RPC_UpdateCosmeticsWithTryonPacked" or "RPC_UpdateCosmeticsWithCollectablesPacked"
				=> (3f, 8f, Talkback.None),
			"RPC_HideAllCosmetics" or "RemoteElevatorButtonPress" => (2f, 6f, Talkback.None),
			"EnableNonCosmeticHandItemRPC" => (4f, 10f, Talkback.None),
			"GrabbedByPlayer" => (2f, 5f, Talkback.None),
			"DroppedByPlayer" => (3f, 6f, Talkback.None),
			"NotifyPartyMerging" or "AddPartyMembers" or "NotifyPartyGameModeChanged" or "TriggerAttractAnimRPC"
				or "RemoteActivateTeleport" or "WhackAMoleButtonPressed" or "GuardianRequestEject"
				or "PlayerLeftZoneRPC" => (1f, 3f, Talkback.None),
			"SetRoomMap_RPC" or "UnloadMap_RPC" or "FireBallistaRPC" => (0.5f, 3f, Talkback.None),
			"ActivateTrigger_RPC" => (60f, 100f, Talkback.None),
			"RPC_BroadcastRoundComplete" or "RefreshShiftCreditRPC" => (0.2f, 2f, Talkback.None),
			"RPC_ReportTag" => (30f, 60f, Talkback.None),
			"RPC_ArtilleryMessage" or "RPC_BatteryMessage" => (320f, 400f, Talkback.None),
			"RemoteSpawnCreature" => (60f, 180f, Talkback.None),
			"RPCWorldShareable" => (10f, 24f, Talkback.None),
			"UpdateFlagColorRPC" => (1f, 2f, Talkback.None),
			"ArcadeGame_JoinGameData_RPC" or "CheckFriendStatusRequestRPC"
				or "NotifyClientsFriendRequestReadyRPC" => (1f, 4f, Talkback.None),
			"GrabBoard_RPC" or "HitRCVehicleRPC" or "RespawnItemRPC" => (5f, 10f, Talkback.None),
			"SendOnTapRPC" => (120f, 240f, Talkback.None),
			"SendOnGrabRPC" or "SendOnReleaseRPC" or "ToolPurchaseV2_RPC" => (10f, 20f, Talkback.None),
			"SendTableDataRPC" => (240f, 480f, Talkback.None),
			"RequestPlacePieceRPC" or "RequestGrabPieceRPC" or "RequestDropPieceRPC" or "RequestShelfSelectionRPC"
				or "RequestFunctionalPieceStateChangeRPC" => (60f, 150f, Talkback.Quiet),
			"RequestBlocksTerminalControlRPC" => (30f, 60f, Talkback.Quiet),
			"RequestPartyGameMode" or "RequestRaceStart_RPC" => (1f, 3f, Talkback.Quiet),
			"RequestSetBallPositionRPC" => (1f, 5f, Talkback.Quiet),
			"RequestGrabBallRPC" or "RequestThrowBallRPC" => (10f, 20f, Talkback.Quiet),
			"RequestLaunchBallRPC" => (5f, 10f, Talkback.Quiet),
			"RequestTerminalControlStatusChange_RPC" => (1f, 4f, Talkback.Quiet),
			"RequestTrigger_RPC" => (50f, 64f, Talkback.Quiet),
			"RequestFortuneRPC" => (0.5f, 3f, Talkback.Quiet),
			"RequestTimerToggleRPC" or "RequestSetTeamRPC" or "RequestResetGameRPC"
				or "RPC_RequestPress" => (2f, 5f, Talkback.Quiet),
			"RPC_RequestCosmetics" => (0.2f, 1f, Talkback.Once),
			"RequestCurrentOwnerFromAuthorityRPC" => (8f, 96f, Talkback.Once),
			"VerifyPartyMember" => (0.5f, 4f, Talkback.Once),
			"RequestRoomInitialization_RPC" or "RequestSyncTriggerHistory_RPC"
				or "RequestDataInitialization" => (0.1f, 2f, Talkback.Once),
			"RequestZoneStateRPC" => (1f, 10f, Talkback.Once),
			"PlayerEnterBuilderRPC" => (60f, 150f, Talkback.Blocks),
			"ToolSnapRequestUpgradeRPC" => (2f, 6f, Talkback.Capped),
			"OwnershipRequested" or "OwnershipRequestDenied" or "RequestGrabEntityRPC" or "RequestThrowEntityRPC"
				or "RequestSnapEntityRPC" or "RequestAttachEntityRPC" or "RequestHitRPC"
				or "RequestGrantPlayerShieldRPC" or "RequestCollectItemRPC" or "RequestApplySeedExtractorStateRPC"
				or "RequestChargeToolRPC" or "RequestDepositCurrencyRPC" or "RequestShiftEnd"
				or "RequestPlayerActionRPC" or "PromotionBotActivePlayerRequestRPC"
				or "ToolPurchaseStationRequestRPC" => (60f, 150f, Talkback.Capped),
			_ => (60f, 150f, Talkback.None),
		};
		var d = new Deets { Name = name, Bucket = "call." + name, Rate = rate, Burst = burst, Reply = reply };
		return Info[name] = d;
	}

	[HarmonyPatch( typeof( PhotonNetwork ), "ExecuteRpc", typeof( Hashtable ), typeof( Player ) )]
	static class Door
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( Hashtable rpcData, Player sender, bool __runOriginal, out Stash __state )
		{
			__state = new Stash { Start = Stopwatch.GetTimestamp(), Prev = Caller };
			Caller = 0;
			if ( !__runOriginal || sender == null )
				return false;

			var who = sender.ActorNumber;
			if ( sender.IsLocal || who == Nuh.MyNumber )
				return true;
			if ( who <= 0 || sender.IsInactive || rpcData == null )
				return false;
			__state.Actor = Caller = who;
			if ( !Nuh.Ok( who, "all the calls", 600, 1200 ) )
				return false;
			var prefix = rpcData[PhotonNetwork.keyByteOne];
			var raw = rpcData[PhotonNetwork.keyByteFour];
			var args = raw as object[];
			if ( rpcData[PhotonNetwork.keyByteZero] is not int viewId
				|| rpcData[PhotonNetwork.keyByteFive] is not byte idx
				|| prefix is not short && rpcData.ContainsKey( PhotonNetwork.keyByteOne )
				|| rpcData[PhotonNetwork.keyByteTwo] is not int || raw != null && args == null
				|| args != null && ( args.Length == 0 || args.Length > maxArgs ) )
				return Strike( who, "weird call", 3 );
			var list = PhotonNetwork.PhotonServerSettings.RpcList;
			if ( idx >= list.Count || string.IsNullOrEmpty( list[idx] ) )
				return Strike( who, "call number made up" );
			var view = PhotonNetwork.GetPhotonView( viewId );
			if ( view == null || view.Prefix != ( prefix is short p ? p : 0 ) )
				return false;

			var d = InfoFor( list[idx] );
			var ok = d.Reply is Talkback.Quiet or Talkback.Once
				? Quiet( who, d.Bucket, d.Rate, d.Burst )
				: Nuh.Ok( who, d.Bucket, d.Rate, d.Burst );
			if ( !ok )
				return false;
			if ( !ArgsMatch( d.Sigs, args ) )
				return Strike( who, "call stuff doesnt fit" );
			if ( !Check( d.Name, args, who, view ) )
				return false;
			if ( d.Reply == Talkback.Blocks && ( args?.Length != 2 || args[1] is not true ) )
				return true;
			return d.Reply == Talkback.None || CanAnswer( sender, d, viewId );
		}

		static Exception Finalizer( Exception __exception, Stash __state )
		{
			Caller = __state.Prev;
			if ( __state.Actor > 0 )
				Nuh.Charge( __state.Actor, Elapsed( __state.Start ) );
			return HandleEx( __exception, __state.Actor );
		}
	}

	static Exception Oops( Exception __exception ) => HandleEx( __exception, Caller );

	static Exception HandleEx( Exception ex, int who )
	{
		if ( ex == null || who <= 0 )
			return ex;
		Nuh.Bonk( who, "call broke", 2 );
		return Nuh.Eat( ex, "calls" );
	}

	static double Elapsed( long start ) => ( Stopwatch.GetTimestamp() - start ) / (double)Stopwatch.Frequency;

	static bool Strike( int who, string why, int weight = 2 )
	{
		Nuh.Nah( who, why, weight );
		return false;
	}
	static bool Quiet( int who, string bucket, float rate, float burst )
	{
		if ( Nuh.OkQuiet( who, bucket, rate, burst ) )
			return true;
		if ( Nuh.Pressure <= 0.01f )
			Nuh.Ok( who, "too many asks", 0.5f, 8 );
		return false;
	}

	static bool CanAnswer( Player sender, Deets d, int view )
	{
		if ( !ReferenceEquals( PhotonNetwork.CurrentRoom?.GetPlayer( sender.ActorNumber ), sender ) )
			return false;
		if ( d.Name == "RequestZoneStateRPC" )
			view = 0;
		var old = Nuh.Now - 1;
		ref var cur = ref Replied[slot];
		if ( cur.Who != null && cur.At > old )
			return false;
		if ( d.Reply is Talkback.Once or Talkback.Blocks )
		{
			foreach ( var r in Replied )
				if ( r.At > old && ReferenceEquals( r.Who, sender ) && r.What == d.Name && r.View == view )
					return false;
		}
		cur = ( Nuh.Now, sender, d.Name, view );
		slot = ( slot + 1 ) % Replied.Length;
		return true;
	}

	static bool ArgsMatch(List<Type[]> sigs, object[] args)
	{
		if (sigs.Count == 0)
			return true;
		var count = args?.Length ?? 0;
		foreach (var types in sigs)
		{
			var i = 0;
			while (i < count && i < types.Length && Fits(types[i], args[i]))
				i++;
			if (i == count && i == types.Length)
				return true;
		}
		return false;
	}

	static bool Fits(Type type, object o)
	{
		if (o == null)
			return !type.IsValueType || Nullable.GetUnderlyingType(type) != null;
		var actual = o.GetType();
		return type == actual || type.IsAssignableFrom(actual)
			|| type.IsEnum && Enum.GetUnderlyingType(type) == actual;
	}

	static bool IntIn( object o, int min, int max ) => o is int i && i >= min && i <= max;
	static bool Finite( object o ) => o is float f && float.IsFinite( f );
	static bool Pos( object o, float far ) => o is Vector3 v && Nuh.Sane( v, far );
	static bool Smol( object o, int max ) => o == null || o is Array a && a.Length <= max;
	static bool Str( object o, int max ) => o == null || o is string s && s.Length <= max;
	static bool Recent( object o, double slack ) => o is double t && Math.Abs( PhotonNetwork.Time - t ) <= slack;
	static bool Owns( PhotonView v, int who ) => v != null && v.OwnerActorNr == who;

	static bool Check( string name, object[] a, int who, PhotonView v ) => name switch
	{
		"OnHandTapRPC" => a is not { Length: >= 5 } || Finite( a[4] ) || Strike( who, "weird tap speed" ),
		"RPC_PlayHandTap" => Owns( v, who ) && ( Finite( a[2] ) || Strike( who, "weird tap" ) ),
		"RPC_PlayDrum" => IntIn( a[0], 0, 256 ) && Finite( a[1] ) || Strike( who, "weird drum" ),
		"RPC_PlaySelfOnlyInstrument" => Owns( v, who ) && IntIn( a[0], 0, 64 ) && IntIn( a[1], 0, 256 )
			&& Finite( a[2] ) || Strike( who, "weird instrument" ),
		"RPC_InitializeNoobMaterial" => Owns( v, who )
			&& ( Finite( a[0] ) && Finite( a[1] ) && Finite( a[2] ) || Strike( who, "broken color" ) ),
		"RPC_UpdateCosmeticsWithTryonPacked" => Smol( a[0], 128 ) && Smol( a[1], 128 )
			|| Strike( who, "too many cosmetics", 3 ),
		"RPC_UpdateCosmeticsWithCollectablesPacked" => Smol( a[0], 96 )
			|| Strike( who, "too many collectables", 3 ),
		"RPC_SetCollectionCycleIndex" => Smol( a[0], 8 ) || Strike( who, "too many cycles", 3 ),
		"RPC_BroadcastSubCosmeticSignal" => Smol( a[0], 8 ) || Strike( who, "too many signals", 3 ),
		"RPC_UpdateQuestScore" => IntIn( a[0], 0, 100000000 ) || Strike( who, "fake quest score" ),
		"RPC_RequestCosmetics" => v.IsMine,
		"GrabbedByPlayer" => Grabby( v, who ),
		"DroppedByPlayer" => v.IsMine && Pos( a[0], 100f ) || Strike( who, "drop too fast" ),
		"TransferOwnershipFromToRPC" => Str( a[1], 36 ) || Strike( who, "weird owner code" ),
		"OwnershipRequested" or "OwnershipRequestDenied" => Str( a[0], 36 ) || Strike( who, "weird owner code" ),
		"NotifyPartyMerging" => Smol( a[0], 10 ) || Strike( who, "weird party list" ),
		"AddPartyMembers" or "PartyFormedSuccessfully" => Str( a[0], 64 ) && Smol( a[2], 10 )
			|| Strike( who, "weird party" ),
		"RequestPartyGameMode" or "NotifyPartyGameModeChanged" => Str( a[0], 64 )
			|| Strike( who, "weird party mode" ),
		"RequestGrabBallRPC" or "GrabBallRPC" => IntIn( a[0], 0, 1024 ) || Strike( who, "ball number made up" ),
		"ThrowBallRPC" => a[6] != null && a.Length > 7 && a[7] is double t && double.IsFinite( t )
			|| Strike( who, "weird ball throw" ),
		"LaunchBallRPC" => a is { Length: > 4 } && Recent( a[4], 3.5 ) || Strike( who, "ball launch time off" ),
		"SetRoomMap_RPC" => NetworkSystem.Instance.SessionIsPrivate || Strike( who, "map swap in public", 3 ),
		"UnloadMap_RPC" => NetworkSystem.Instance.SessionIsPrivate || Strike( who, "map unload in public", 5 ),
		"SyncTriggerHistory_RPC" => Smol( a[0], 4096 ) || Strike( who, "trigger history too big", 3 ),
		"InitTimersMasterRPC" => a[1] is byte[] { Length: <= 256 } b && IntIn( a[0], 1, b.Length )
			|| Strike( who, "weird timer", 3 ),
		"RaceLockInParticipants_RPC" => a[1] is Array { Length: <= 20 } || Strike( who, "too many racers" ),
		"RequestSetGameStateRPC" => Ballin( a, who ),
		"RPC_ArtilleryMessage" => ( Finite( a[2] ) || Strike( who, "broken cannon" ) )
			&& ( a[0] is not (byte)4 || Nuh.Ok( who, "cannon spam", 1, 3 ) ),
		"RPC_BatteryMessage" => Finite( a[2] ) || Strike( who, "broken battery" ),
		"RemoteSpawnCreature" => a is not { Length: >= 3 } || a[2] == null || a[2] is object[] { Length: <= 8 }
			|| Strike( who, "weird critter spawn" ),
		"RemoteUpdatePlayerCrittersActorData" => a[0] is object[] arr && arr.Length % 4 == 0 && arr.Length <= 4096
			|| Strike( who, "weird critter rig stuff", 3 ),
		"RemoteUpdateCritterData" => a[0] is object[] { Length: <= 16384 }
			|| Strike( who, "weird critter stuff", 3 ),
		"UpdateFlagColorRPC" => Strike( who, "old flag call" ),
		"ArcadeGame_JoinGameData_RPC" => a[0] is double at && double.IsFinite( at )
			&& IntIn( a[1], 0, int.MaxValue ) && Math.Abs( PhotonNetwork.Time - at ) <= 30
			&& a[2] is object[] { Length: <= 64 } || Strike( who, "weird arcade join", 3 ),
		"CheckFriendStatusRequestRPC" or "NotifyClientsFriendRequestReadyRPC" => v.ControllerActorNr == who,
		"GuardianRequestEject" => PhotonNetwork.IsMasterClient,
		"SendTableDataRPC" => TableData( a, who, v ),
		"CreateItemRPC" => CreateItems( a, who ),
		"DestroyItemRPC" => a[0] is int[] { Length: <= 512 } && IsAuthority( v, who ),
		"ApplyStateRPC" or "ApplyDestinationRPC" or "ApplyBehaviorRPC" =>
			a[0] is int[] { Length: <= 512 } ids && a[1] is Array vals && ids.Length == vals.Length
				? IsAuthority( v, who )
				: Strike( who, "bad entity lists", 3 ),
		"ApplyJumpRPC" => Finite( a[3] ) && Finite( a[4] ) && (float)a[3] is > 0 and <= 5
			&& (float)a[4] is > 0 and <= 5 || Strike( who, "weird jump size" ),
		"GrabEntityRPC" => a[3] != null,
		"ThrowEntityRPC" => a[6] != null
			&& ( Pos( a[4], 1000f ) && Pos( a[5], 1000f ) || Strike( who, "weird throw" ) ),
		"SnapEntityRPC" => a[5] != null,
		"SIClientToClientRPC" => SiClient( a, who ),
		"SIAuthorityToClientRPC" => a[1] is not object[] sd ? Strike( who, "weird si stuff" )
			: sd.Length > 32 ? Strike( who, "si boss stuff too big" )
			: a[0] is not 5 || sd.Length > 0 && Pos( sd[0], 10000 ) || Strike( who, "si party spot off" ),
		"SIClientToAuthorityRPC" => a[1] is object[] { Length: <= 32 } || Strike( who, "weird si stuff" ),
		"RemoteSingleDoorState" => IntIn( a[0], 0, 1024 ) || Strike( who, "door number made up" ),
		"ActivateTeleportVFX" => a[1] is short and >= 0 || Strike( who, "teleporter number made up" ),
		"SendMothershipIdRPC" => a[0] is string { Length: <= 40 } || Strike( who, "weird mothership id" ),
		"RequestGrantPlayerShieldRPC" => a[0] is int id && id == who && a[3] is int flags && ( flags & ~7 ) == 0
			|| Strike( who, "fake shield", 3 ),
		"ApplyPlayerActionRPC" => a[0] is not 1 || IntIn( a[2], 0, 1024 ) || Strike( who, "dig depth made up", 3 ),
		"ApplyShiftStartRPC" => Str( a[2], 64 ) || Strike( who, "weird shift id" ),
		"RPC_ReportSlingshotHit" => Pew( a, who ),
		"SetVelocity" => Rope( a, who ),
		_ => true,
	};

	static bool Grabby( PhotonView v, int who )
	{
		if ( !v.IsMine )
			return Strike( who, "grabbed someone elses rig", 3 );
		if ( !VRRigCache.Instance.TryGetVrrig( who, out var rig ) )
			return Strike( who, "guardian grab from way far", 3 );
		var diff = rig.Rig.transform.position - GorillaTagger.Instance.offlineVRRig.transform.position;
		return diff.sqrMagnitude <= 64 || Strike( who, "guardian grab from way far", 3 );
	}

	static bool SiClient( object[] a, int who )
	{
		if ( a[1] is not object[] args )
			return Strike( who, "weird si stuff" );
		if ( args.Length > 32 )
			return Strike( who, "si chat too big" );
		if ( a[0] is 0 )
			return SiLevels( args, who );
		if ( a[0] is not 3 || args.Length != 3 || args[2] is not object[] { Length: 4 } shot )
			return true;
		foreach ( var x in shot )
			if ( x is Vector3 pos && !Nuh.Sane( pos, 10000 ) || x is Quaternion rot && !Nuh.Sane( rot ) )
				return Strike( who, "broken si shot", 3 );
		return true;
	}

	static bool SiLevels( object[] d, int who )
	{
		if ( d.Length != 8 || d[0] is not int[] { Length: 6 } || d[1] is not int[] { Length: 2 }
			|| d[2] is not bool[][] { Length: <= 64 } tree || d[6] is not int[] ids || d[7] is not int[] got
			|| ids.Length != got.Length || ids.Length > 16 )
			return Strike( who, "weird si levels", 3 );
		foreach ( var page in tree )
			if ( page is not { Length: <= 512 } )
				return Strike( who, "weird si tree page", 3 );

		var so = SIPlayer.progressionSO;
		if ( so == null )
			return true;
		if ( tree.Length != so.TreePageCount )
			return Strike( who, "si tree doesnt match", 3 );
		for ( var i = 0; i < tree.Length; i++ )
			if ( tree[i].Length != so.TreeNodeCounts[i] )
				return Strike( who, "si tree doesnt match", 3 );
		return true;
	}

	static bool Ballin( object[] a, int who )
	{
		if ( a is not { Length: >= 7 } )
			return true;
		for ( var i = 2; i < 7; i++ )
			if ( !Smol( a[i], 64 ) )
				return Strike( who, "monkeball lists too big", 3 );
		if ( a[3] is not int[] teams )
			return true;
		var game = MonkeBallGame.Instance;
		var max = game ? game.team.Count : 8;
		foreach ( var team in teams )
			if ( team < -1 || team >= max )
				return Strike( who, "bad monkeball team", 3 );
		return true;
	}
	static bool Pew( object[] a, int who )
	{
		if ( a[1] is not Vector3 hit || !Nuh.Sane( hit, 10000 ) )
			return Strike( who, "broken slingshot hit" );
		if ( !PhotonNetwork.IsMasterClient || a[0] is not Player target )
			return true;
		if ( !VRRigCache.Instance.TryGetVrrig( target, out var rig ) )
			return true;
		return ( rig.Rig.transform.position - hit ).sqrMagnitude <= 100 || Strike( who, "slingshot hit way off" );
	}

	static bool Rope( object[] a, int who )
	{
		if ( a?.Length == 4 )
			return Pos( a[2], 10000 ) || Strike( who, "rope too fast" );
		if ( a?.Length != 5 )
			return true;
		if ( !IntIn( a[0], a[2] is false ? 0 : 1, 256 ) || !Pos( a[1], 10000 ) )
			return Strike( who, "weird old rope", 3 );
		var spin = a[3] as Vector3[];
		var vel = a[4] as Vector3[];
		if ( spin == null && vel == null )
			return true;
		if ( spin == null || vel == null || spin.Length > 256 || vel.Length < spin.Length || vel.Length > 256 )
			return Strike( who, "old rope lists off", 3 );
		for ( var i = 0; i < spin.Length; i++ )
			if ( !Nuh.Sane( spin[i], 100000 ) || !Nuh.Sane( vel[i], 10000 ) )
				return Strike( who, "broken old rope", 3 );
		return true;
	}

	static bool CreateItems( object[] a, int who )
	{
		if ( a?.Length != 6 || a[0] is not int[] { Length: <= 256 } ids )
			return Strike( who, "new things dont line up", 3 );
		for ( var i = 1; i < 6; i++ )
			if ( a[i] is not Array arr || arr.Length != ids.Length )
				return Strike( who, "new things dont line up", 3 );
		return true;
	}

	static bool TableData( object[] a, int who, PhotonView v )
	{
		if ( a?.Length == 2 )
			return a[1] is byte[] { Length: <= 1000 } buf && IntIn( a[0], 1, buf.Length )
				|| Strike( who, "weird builder table", 3 );
		if ( a?.Length != 3 || !IntIn( a[0], 0, 29 ) || !IntIn( a[1], 1, 15360 ) || a[2] is not byte[] { Length: 512 }
			|| (int)a[0] * 512 >= (int)a[1] )
			return Strike( who, "weird thing table", 3 );
		if ( (int)a[0] == 0 && !Nuh.Ok( who, "zone dumps", 0.2f, 3 ) )
			return false;
		return IsAuthority( v, who ) && AskedFor( v.GetComponent<GameEntityManager>(), who, (int)a[0], (int)a[1] );
	}

	static bool AskedFor( GameEntityManager mgr, int who, int part, int total )
	{
		if ( mgr == null )
			return true;
		var bozo = PhotonNetwork.CurrentRoom?.GetPlayer( who );
		if ( bozo == null || !Asks.TryGetValue( mgr, out var ask ) || ask.Owner == null
			|| mgr.zoneStateData?.state != GameEntityManager.ZoneState.WaitingForState )
			return false;
		if ( !ReferenceEquals( ask.Owner, bozo ) )
			return Strike( who, "zone dump nobody asked for", 3 );
		if ( part == 0 )
		{
			if ( ask.Total > 0 || Nuh.Now - ask.At > 30 )
				return false;
			ask.Total = total;
			ask.Next = 1;
			return true;
		}
		if ( ask.Total == 0 || ask.Next * 512 >= ask.Total )
			return false;
		if ( part != ask.Next || total != ask.Total )
			return Strike( who, "zone dump out of order", 3 );
		ask.Next++;
		return true;
	}

	[HarmonyPatch( typeof( GameEntityManager ), nameof( GameEntityManager.SetZoneState ) )]
	static class ZoneAsk
	{
		static void Prefix( GameEntityManager __instance, GameEntityManager.ZoneState newState )
		{
			if ( newState != GameEntityManager.ZoneState.WaitingForState ) {
				Asks.Remove( __instance );
				return;
			}
			if ( __instance.zoneStateData?.state == newState )
				return;
			var auth = __instance.GetAuthorityPlayer();
			var owner = auth == null ? null : PhotonNetwork.CurrentRoom?.GetPlayer( auth.ActorNumber );
			Asks[__instance] = new Ask { Owner = owner, At = Nuh.Now };
		}
	}

	static bool IsAuthority( PhotonView view, int who )
	{
		var p = PhotonNetwork.CurrentRoom?.GetPlayer( who );
		if ( p == null )
			return false;
		var mgr = view.GetComponent<GameEntityManager>();
		if ( mgr == null && view.TryGetComponent<GameAgentManager>( out var agents ) )
			mgr = agents.entityManager;
		return mgr == null || mgr.guard == null || mgr.guard.actualOwner == null || mgr.IsAuthorityPlayer( p );
	}

	[HarmonyPatch( typeof( GRElevatorManager ), "TeleportDelay" )]
	static class Ride
	{
		static void Prefix( int __2 )
		{
			rideRoom = PhotonNetwork.CurrentRoom;
			rideBoss = rideRoom?.GetPlayer( __2 );
			rideAt = Nuh.Now;
		}
	}


	[HarmonyPatch( typeof( NetworkSystemPUN ), nameof( NetworkSystemPUN.OnPlayerLeftRoom ), typeof( Player ) )]
	static class Bye
	{
		static void Prefix( Player __0 )
		{
			if ( ReferenceEquals( __0, rideBoss ) )
				rideRoom = null;
			Pending.Remove( __0.ActorNumber );
		}
	}

	[HarmonyPatch( typeof( PUNErrorLogging ), nameof( PUNErrorLogging.PUNError ),
		typeof( EventData ), typeof( Exception ) )]
	static class Oopsies
	{
		static bool Prefix( EventData __0 )
		{
			if ( __0.Sender > 0 && __0.Sender == Nuh.MyNumber )
				return true;
			if ( Nuh.Cooked( __0.Sender ) )
				return false;
			if ( Nuh.Now - errsAt >= 2 ) {
				errsAt = Nuh.Now;
				errs = 0;
			}
			return ++errs <= 4;
		}

		static Exception Finalizer( Exception __exception )
		{
			return EatRoom( __exception );
		}
	}

	[HarmonyPatch( typeof( RoomSystem ), nameof( RoomSystem.OnEvent ),
		typeof( byte ), typeof( object ), typeof( int ) )]
	static class RoomStuff
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( byte code, object data, int source, bool __runOriginal, out long __state )
		{
			__state = 0;
			if ( !__runOriginal )
				return false;
			if ( code != 3 || Nuh.IsMe( source ) )
				return true;
			__state = Stopwatch.GetTimestamp();
			if ( Nuh.Cooked( source ) )
				return false;

			if ( data is not object[] { Length: 2 or 3 } arr )
				return Strike( source, "weird room ev", 3 );
			if ( arr[0] is not int )
				return Strike( source, "room ev tick off" );
			if ( arr[1] is not byte kind )
				return Strike( source, "room ev kind off" );
			var raw = arr.Length == 3 ? arr[2] : null;
			var args = raw as object[];
			if ( raw != null && args == null )
				return Strike( source, "room ev junk type off" );
			if ( args?.Length > 64 )
				return Strike( source, "room ev junk too big", 3 );

			var (rate, burst) = kind switch
			{
				0 or 1 or 15 => (30f, 80f),
				2 or 9 or 14 => (10f, 20f),
				3 or 6 => (24f, 60f),
				4 or 7 or 10 or 11 => (0.5f, 3f),
				5 or 101 or 102 => (20f, 40f),
				8 => (3f, 6f),
				12 => (3f, 8f),
				13 => (2f, 5f),
				100 => (1f / 3f, 10f),
				103 => (100f, 400f),
				104 => (200f, 600f),
				105 => (50f, 200f),
				106 => (30f, 60f),
				_ => (0f, 0f),
			};
			if ( burst == 0 )
				return Nuh.Ok( source, "room ev mystery", 20, 40 );
			var ok = kind == 100
				? Quiet( source, EvBuckets[kind], rate, burst )
				: Nuh.Ok( source, EvBuckets[kind], rate, burst );
			return ok && Ev3( kind, args, source );
		}

		static Exception Finalizer( Exception __exception, int source, long __state )
		{
			if ( __state != 0 )
				Nuh.Charge( source, Elapsed( __state ) );
			return EatRoom( __exception );
		}
	}

	static bool Ev3( byte kind, object[] a, int who ) => kind switch
	{
		0 => Launch( a, who ),
		1 => Splat( a, who ),
		2 => Nuh.Master( who ) && ( a is { Length: >= 1 } && IntIn( a[0], 0, 16 ) || Strike( who, "weird status" ) ),
		3 => Sound( a, who ),
		4 or 7 or 10 or 11 => Follow( kind, a, who ),
		5 => a is { Length: >= 1 },
		6 => a is not { Length: >= 2 } || a[0] is not int target || a[1] is not int
			? Strike( who, "weird player effect" )
			: target == who || Strike( who, "effect on someone else" ),
		8 => Nuh.Master( who ) && ( a is { Length: >= 1 } && Pos( a[0], 100 ) || Strike( who, "weird launch", 3 ) ),
		9 => a is { Length: >= 3 } && Pos( a[0], 10000 ) && Finite( a[1] ) && a[2] is int
			|| Strike( who, "weird hit" ),
		12 => Lava( a, who ),
		13 or 14 => a is { Length: 1 } && a[0] is int || Strike( who, "room ev number off" ),
		15 => a is { Length: >= 3 } && a[0] is int && a[1] is int && Pos( a[2], 10000 )
			|| Strike( who, "weird catch" ),
		100 => a is { Length: 1 } && a[0] is int,
		103 => Nuh.Master( who )
			&& ( a is { Length: >= 4 } && IntIn( a[3], 0, 512 * 1024 ) || Strike( who, "dirt chunk too big", 5 ) ),
		104 => Nuh.Master( who ) && a is { Length: 3 } && a[0] is int && a[1] is int n && n > 0
			&& a[2] is byte[] chunk && n <= chunk.Length && chunk.Length <= 1000,
		105 => Nuh.Master( who ) && a?.Length == 3 && a[2] is byte[] { Length: <= 1000 },
		106 => Nuh.Master( who ) && a?.Length == 1 && a[0] is Array { Length: <= 20 },
		_ => true,
	};

	static bool Launch(object[] a, int who)
	{
		if (a is not { Length: >= 9 })
			return Strike(who, "launch missing stuff");
		if (a[0] is not Vector3 pos || a[1] is not Vector3 vel)
			return Strike(who, "weird launch");
		if (!Nuh.Sane(pos, 10000) || !Nuh.Sane(vel, 10000))
			return Strike(who, "broken launch", 3);
		if (a[2] is not int || a[3] is not int || a[4] is not bool)
			return Strike(who, "launch stuff off");
		for (var i = 5; i < 9; i++)
			if (a[i] is not byte)
				return Strike(who, "launch color off");
		return true;
	}

	static bool Splat(object[] a, int who)
	{
		if (a is not { Length: >= 6 })
			return Strike(who, "splat missing stuff");
		if (!Pos(a[0], 10000))
			return Strike(who, "broken splat spot", 3);
		if (!Finite(a[1]) || !Finite(a[2]) || !Finite(a[3]) || !Finite(a[4]))
			return Strike(who, "splat stuff off");
		return a[5] is int;
	}
	static bool Sound(object[] a, int who)
	{
		if (RoomSystem.GetLowestActorNumberPlayer()?.ActorNumber != who)
			return false;
		if (a is not { Length: 3 or 4 })
			return Strike(who, "weird sound");
		if (a[0] is not int || a[1] is not float vol || !float.IsFinite(vol) || a[2] is not bool)
			return Strike(who, "sound stuff off");
		if (vol < 0 || vol > 1)
			a[1] = Mathf.Clamp01(vol);
		return a.Length != 4 || a[3] is int || Strike(who, "sound target off");
	}

	static bool Lava( object[] a, int who )
	{
		if ( a is not { Length: 25 } || a[0] is not byte || a[1] is not byte state || state > 4
			|| a[2] is not double t || !double.IsFinite( t ) || !Finite( a[3] ) )
			return Strike( who, "weird lava" );
		for ( var i = 4; i < 25; i++ )
			if ( a[i] is not int )
				return Strike( who, "weird lava votes" );
		return true;
	}

	static bool Digits( object o, int len )
	{
		if ( o is not string s || s.Length != len )
			return false;
		foreach ( var c in s )
			if ( c is < '0' or > '9' )
				return false;
		return true;
	}

	static bool Follow( byte kind, object[] a, int who )
	{
		if ( a is not { Length: 2 } || !Digits( a[0], 10 ) || !Digits( a[1], 8 ) )
			return Strike( who, "weird tagalong", 3 );
		var room = PhotonNetwork.CurrentRoom;
		var p = room?.GetPlayer( who );
		var net = NetworkSystem.Instance;
		if ( p == null || p.IsInactive || net.groupJoinInProgress )
			return false;
		var sender = net.GetPlayer( who );
		if ( sender == null || sender.ActorNumber != who || string.IsNullOrEmpty( sender.UserId )
			|| sender.UserId != p.UserId )
			return false;
		if ( kind == 4 )
			return RoomSystem.WasRoomPrivate;
		if ( kind == 7 )
			return FriendshipGroupDetection.Instance.IsInMyGroup( sender.UserId );
		if ( RoomSystem.WasRoomPrivate )
			return false;
		if ( kind == 10 )
		{
			var ok = ReferenceEquals( rideRoom, room ) && ReferenceEquals( rideBoss, p ) && Nuh.Now - rideAt <= 15;
			if ( ok )
				rideRoom = null;
			return ok;
		}

		var me = GRPlayer.GetLocal();
		if (me == null)
			return false;
		var sd = me.shuttleData;
		if (sd.state is < GRPlayer.ShuttleState.Moving or > GRPlayer.ShuttleState.Teleport)
			return false;
		var shuttle = GRElevatorManager.GetShuttle(sd.currShuttleId);
		if (shuttle == null)
			return false;
		var owner = shuttle.GetOwner();
		return owner != null ? owner.ActorNumber == who : sd.ownerUserId == sender.UserId;
	}

	[HarmonyPatch( typeof( PlayerCosmeticsSystem ), nameof( PlayerCosmeticsSystem.OnNetEvent ),
		typeof( byte ), typeof( object ), typeof( int ) )]
	static class Drip
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( byte code, int source )
		{
			if ( code != 199 || Nuh.IsMe( source ) )
				return true;
			if ( Nuh.Cooked( source ) || !Quiet( source, "cosmetic ask", 0.3f, 3 ) )
				return false;
			var p = PhotonNetwork.CurrentRoom?.GetPlayer( source );
			var queue = PlayerCosmeticsSystem.playersToLookUp;
			if ( p == null || p.IsInactive || queue.Count >= 32 )
				return false;
			foreach ( var q in queue )
				if ( q.ActorNumber == source )
					return false;

			if ( !PlayerCosmeticsSystem.userCosmeticCallback.TryGetValue( source, out var cb ) || !cb.PendingUpdate )
			{
				Pending.Remove( source );
				return Nuh.OkQuiet( source, "cosmetic lookup", 0.3f, 1 );
			}
			var now = Nuh.Now;
			if ( Pending.TryGetValue( source, out var last ) && ReferenceEquals( last.Player, p ) && now < last.Until )
				return false;
			if ( Pending.Count >= 32 && !Pending.ContainsKey( source ) )
				return false;
			Pending[source] = ( p, now + 15 );
			return true;
		}

		static Exception Finalizer( Exception __exception ) => EatRoom( __exception );
	}

	[HarmonyPatch( typeof( SubscriptionGifting ), "OnEvent", typeof( byte ), typeof( object ), typeof( int ) )]
	static class Presents
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix(byte code, int source) => Nuh.IsMe(source)
			|| !Nuh.Cooked(source) && (code == 53 ? Nuh.Ok(source, "gift spam", 0.5f, 3) : code != 52);

		static Exception Finalizer(Exception __exception) => Nuh.Eat(__exception, "room stuff");
	}

	static Exception EatRoom( Exception ex ) => Nuh.Eat( ex, "room stuff" );
}

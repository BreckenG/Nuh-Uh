using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using ExitGames.Client.Photon;
using UnityEngine;
using GorillaTag.Cosmetics;
using GorillaTagScripts;
using static HarmonyLib.AccessTools;
using System.Diagnostics;
using GorillaNetworking.ScheduledEvents;

namespace NuhUh;

public static class Rigs
{
	const string BadName = "BADGORILLA";
	const uint MaxFit = 26 * 26 * 26 * 26 * 26;

	static readonly Dictionary<int, int> Crashes = new();
	static readonly List<GorillaIK> Benched = new();
	static bool swapping;

	public static void Init() => Nuh.NewRoom += () =>
	{
		lock ( Crashes )
			Crashes.Clear();
	};

	static int Actor( NetPlayer p ) => p?.ActorNumber ?? 0;
	static int RigActor( VRRig rig ) => rig ? Actor( rig.creator ) : 0;

	static bool NotMe( PhotonMessageInfo info, out int who )
	{
		who = info.Sender?.ActorNumber ?? 0;
		return !Nuh.IsMe( who );
	}
	static bool Skip( PhotonStream stream, PhotonMessageInfo info, out int who ) =>
		!NotMe( info, out who ) || stream.IsWriting;

	static bool Nope( int who, string reason, int weight )
	{
		Nuh.Nah( who, reason, weight );
		return false;
	}

	static bool Rate( PhotonMessageInfo info, string bucket, float rate, float burst ) =>
		!NotMe( info, out var who ) || Nuh.Ok( who, bucket, rate, burst );

	static bool Check( PhotonMessageInfo info, string bucket, float rate, float burst, bool ok, string reason ) =>
		!NotMe( info, out var who ) ||
		( Nuh.Ok( who, bucket, rate, burst ) && ( ok || Nope( who, reason, 3 ) ) );

	static Exception Catch( Exception e, int who, string where ) =>
		e == null || Nuh.IsMe( who ) ? e : Nuh.Eat( e, where );

	static Exception ReadCatch( Exception e, PhotonStream stream, PhotonMessageInfo info )
	{
		if ( e == null || stream.IsWriting )
			return e;
		if ( NotMe( info, out var who ) )
		{
			int n;
			lock ( Crashes )
			{
				Crashes.TryGetValue( who, out n );
				if ( n < 3 )
					Crashes[who] = n + 1;
			}
			if ( n < 3 )
				Nuh.Bonk( who, "rig read threw", 1 );
		}
		return Catch( e, who, "rig read" );
	}

	static bool NameOk( string name )
	{
		if ( name == null || name.Length > 64 )
			return false;
		foreach ( var c in name )
			if ( c == '<' || c == '>' || char.IsControl( c ) )
				return false;
		return true;
	}


	static void CleanProps( Hashtable changes, Hashtable old, bool lobby )
	{
		if ( ReferenceEquals( changes, old ) )
			return;

		var left = 256 - ( old?.Count ?? 0 );
		List<object> bad = null;
		foreach ( var pair in changes )
		{
			if ( pair.Key is not string key )
				continue;
			if ( key.Length <= 128 && PropOk( key, pair.Value, lobby ) &&
				( pair.Value == null || old?.ContainsKey( key ) == true || left-- > 0 ) )
				continue;
			( bad ??= new() ).Add( key );
		}

		if ( bad == null )
			return;
		foreach ( var key in bad )
			changes.Remove( key );
		Nuh.Nah( 0, "bad props", 0 );
	}

	static bool PropOk( string key, object val, bool lobby )
	{
		if (val == null)
			return true;

		if (lobby)
		{
			switch (key)
			{
				case "redScore":
				case "blueScore":
					return val is int;
				case "roomControlsEnabled":
				case "roomControlsEligible":
					return val is bool;
				case "blockedUsers":
				case "mutedUsers":
					if (val is not Hashtable list || list.Count > 2048)
						return false;
					foreach (var pair in list)
						if (pair.Key is not string { Length: <= 256 } || pair.Value is not long)
							return false;
					return true;
				case "gameMode":
				case "matchId":
					return val is string { Length: <= 512 };
				case "scheduledEventState":
					return val is string { Length: <= 128 };
			}
		}
		else
		{
			switch (key)
			{
				case "didTutorial":
				case "isRedTeam":
					return val is bool;
				case "mothershipId":
				case "platform":
					return val is string { Length: <= 256 };
				case "gtfcExpirationTime":
					return val is long stamp && stamp >= -62135596800L && stamp <= 253402300799L;
				case "giftDeploy":
					return val is object[] { Length: 2 } gift && gift[0] is string { Length: <= 128 } && gift[1] is int;
			}
		}

		return val switch
		{
			string s => s.Length <= 4096,
			float f => Nuh.Finite( f ),
			double d => !double.IsInfinity( d ) && !double.IsNaN( d ),
			byte[] b => b.Length <= 16384,
			Array a => a.Length <= 256,
			Hashtable h => h.Count <= 128,
			_ => true,
		};
	}

	static bool FitOk( int[] fit )
	{
		if ( fit == null )
			return false;
		if ( fit.Length == 0 )
			return true;
		if ( fit.Length < 2 || fit.Length > 37 || (uint)fit[1] > 7 )
			return false;

		var open = (uint)fit[0] | ( (ulong)(uint)fit[1] << 32 );
		for ( var i = 2; i < fit.Length; i++ )
		{
			if ( open == 0 || ( fit[i] != -55 && (uint)fit[i] >= MaxFit ) )
				return false;
			open &= open - 1;
		}
		return open == 0;
	}

	static bool StashOk( int id, int slot ) => (uint)id < MaxFit && slot >= -1 && slot <= 4095;

	static int OwnerOf( bool offline, NetPlayer p ) => offline ? 0 : Actor( p );
	static float ClampPos( float f ) => Nuh.Finite( f ) ? Mathf.Clamp( f, -1024f, 1024f ) : 0f;

	static bool RotOk( Quaternion q )
	{
		var len = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
		return Nuh.Sane( q ) && len >= 0.98f && len <= 1.02f;
	}

	static bool Packed( int bits, int shift, int mask, float step, float low, float max )
	{
		var x = ( ( bits >> ( shift * 2 ) ) & mask ) * step + low;
		var y = ( ( bits >> shift ) & mask ) * step + low;
		var z = ( bits & mask ) * step + low;
		return x * x + y * y + z * z <= max;
	}

	static bool PackedRot( int bits ) => Packed( bits, 9, 511, 0.0027675421f, -0.707107f, 0.8f );
	static bool CarRot( int bits ) => Packed( bits, 10, 1023, 0.0009775171f * 2f, -1f, 1f );
	static bool HandOk( object v ) => v is long bits && PackedRot( (int)( bits >> 33 ) );

	struct Reader
	{
		readonly object[] items;
		int pos;
		public Room Lobby;
		public bool Ghosty;

		public Reader( PhotonStream stream ) : this()
		{
			items = stream.ToArray();
			pos = stream.currentItem;
		}

		public object Next() => items != null && (uint)pos < (uint)items.Length ? items[pos++] : null;
		public bool Is<T>() => Next() is T;
		public bool Slot( int max ) => Next() is int n && n >= -1 && n <= max;
		public bool Vec( float max ) => Next() is Vector3 v && Nuh.Sane( v, max );
		public bool Timer() => Next() is float f && Nuh.Sane( f, 10000000f );
		public bool Rot() => Next() is Quaternion q && RotOk( q );

		public bool Players( int count, bool unique, bool iced = false, bool pairs = false )
		{
			var first = pos;
			for ( var i = 0; i < count; i++ )
			{
				var here = pos;
				if ( Next() is not int id || id < -1 || id == 0 )
					return false;
				if ( unique && id != -1 )
					for ( var k = first; k < here; k += iced || pairs ? 2 : 1 )
						if ( (int)items[k] == id )
							return false;
				if ( pairs && ( id < 1 || Next() is not int other || other < 1 ) )
					return false;
				if ( iced && ( id < 1 || !Timer() ) )
					return false;
				if ( iced && Lobby != null && Lobby.GetPlayer( id ) == null )
					Ghosty = true;
			}
			return true;
		}
	}

	static bool PoseOk( Reader r )
	{
		if ( r.Next() is not int head || !PackedRot( head ) )
			return false;
		if ( r.Next() is not int body || !PackedRot( body ) || r.Next() is not bool ik )
			return false;
		if ( ik && ( r.Next() is not int torso || !PackedRot( torso ) || !r.Is<short>() || !r.Is<short>() ) )
			return false;
		if ( !HandOk( r.Next() ) || !HandOk( r.Next() ) || !r.Is<long>() || r.Next() is not int fingers )
			return false;
		if ( (uint)fingers >= 100000000u || r.Next() is not int flags || !r.Is<short>() )
			return false;

		if ( ( flags & 0x400 ) != 0 )
		{
			if ( !r.Is<int>() || r.Next() is not int bone || (uint)bone > 255 || !r.Is<bool>() || !r.Is<bool>() )
				return false;
			if ( !r.Vec( 100000f ) )
				return false;
		}
		else if ( ( flags & 0x8000 ) != 0 )
		{
			if ( !r.Is<int>() || !r.Is<bool>() || !r.Is<bool>() || !r.Vec( 100000f ) || !r.Is<bool>() )
				return false;
		}

		if ( ( flags & 0x2000 ) != 0 && ( !HandOk( r.Next() ) || !r.Is<short>() || !r.Is<int>() ) )
			return false;
		if ( ( flags & 0x1000 ) != 0 )
		{
			if ( !r.Is<bool>() || !r.Is<bool>() || r.Next() is not int left || left < 0 || !r.Is<bool>() )
				return false;
			if ( r.Next() is not int right || right < 0 || !r.Is<bool>() || !r.Timer() || !r.Timer() )
				return false;
		}
		if ( ( flags & 0x10000 ) != 0 && !HandOk( r.Next() ) )
			return false;
		return r.Is<long>() && r.Is<int>();
	}

	static bool HeldOk( Reader r, int count )
	{
		if ( r.Next() is not long mask )
			return false;

		for ( var i = 0; i < 5; i++ )
		{
			if ( ( mask & ( 1 << i ) ) == 0 )
				continue;
			if ( r.Next() is not long v || (uint)v >= (uint)count )
				return false;
			var slot = (byte)( v >> 32 );
			var pocket = (byte)( v >> 48 );
			if ( ( slot & ( slot - 1 ) ) != 0 || ( pocket & ( pocket - 1 ) ) != 0 || pocket > 16 )
				return false;
		}

		if ( !r.Is<int>() || !r.Slot( 65535 ) || !r.Slot( 65535 ) || r.Next() is not int layers || (uint)layers > 15 )
			return false;
		for ( var i = 0; i < 5; i++ )
			if ( !r.Slot( 4095 ) )
				return false;

		var n = (int)( mask >> 12 ) & 15;
		if ( n == 0 )
			return true;
		if ( n <= 3 )
			return r.Is<int>();
		return r.Is<long>() && ( n <= 6 || r.Is<long>() );
	}

	static bool GameOk( ref Reader r, string mode )
	{
		if ( mode == "GorillaHuntManager" )
			return r.Players( 10, false ) && r.Players( 10, false ) && r.Is<bool>() && r.Is<bool>() && r.Is<int>();

		if ( mode == "GorillaPaintbrawlManager" )
		{
			for ( var i = 0; i < 10; i++ )
			{
				if ( !r.Players( 1, false ) || r.Next() is not int lives || (uint)lives > 3 )
					return false;
				if ( r.Next() is not int mood || (uint)mood > 127 )
					return false;
			}
			return r.Next() is int step && (uint)step <= 6;
		}

		if ( !r.Is<bool>() || !r.Players( 1, false ) || !r.Players( 20, false ) || r.Next() is not int tagged )
			return false;
		if ( (uint)tagged > 20 || !r.Players( tagged, true, pairs: true ) )
			return false;

		return mode switch
		{
			"GorillaFreezeTagManager" =>
				r.Next() is int frozen && (uint)frozen <= 20 && r.Players( frozen, true, iced: true ),
			"GorillaTagCompetitiveManager" => r.Next() is int round && (uint)round <= 4 && r.Timer(),
			"SuperInfectionGame" => r.Next() is short phase && (uint)phase <= 5,
			"GorillaPropHuntGameManager" => r.Is<int>() && r.Is<long>(),
			_ => true,
		};
	}

	static bool Skim( PhotonStream stream, int who, int count, bool ok, bool allowed, string reason )
	{
		if ( allowed && ok )
			return true;
		if ( allowed )
			Nope( who, reason, 4 );
		if ( stream.ToArray() is object[] arr )
			stream.currentItem = Math.Min( arr.Length, stream.currentItem + count );
		return false;
	}

	static bool Toy( PhotonStream stream, int who, int count, bool ok ) =>
		Skim( stream, who, count, ok, Nuh.OkQuiet( who, "rig toys", 1200, 1800 ), "bad rig toy" );

	static bool MoveOk( ref Reader r, PhotonMessageInfo info, bool stiff, bool speedy )
	{
		if ( r.Next() is not Vector3 pos || !Nuh.Sane( pos, 2048f ) )
			return false;
		if ( stiff && !r.Rot() )
			return false;
		if ( !speedy )
			return true;
		if ( r.Next() is not Vector3 vel || !Nuh.Sane( vel, stiff ? 500f : 4096f ) )
			return false;
		var lag = (float)Math.Min( 10.0, Math.Abs( PhotonNetwork.Time - info.SentServerTime ) );
		return Nuh.Sane( pos + vel * lag, 4096f );
	}

	static bool SlideOk( PhotonStream stream, PhotonMessageInfo info, bool pos, bool rot, bool scale,
		out int count )
	{
		var r = new Reader( stream );
		count = ( pos ? 2 : 0 ) + ( rot ? 1 : 0 ) + ( scale ? 1 : 0 );
		return ( !pos || MoveOk( ref r, info, false, true ) ) && ( !rot || r.Rot() ) &&
			( !scale || r.Vec( 100f ) );
	}

	static void Bench( GorillaIK ik )
	{
		if ( Benched.Count < 64 && !Benched.Contains( ik ) )
			Benched.Add( ik );
	}

	[HarmonyPatch( typeof( GorillaIKMgr ), "RegisterIK" )]
	static class IkIn
	{
		static bool Prefix( GorillaIKMgr __instance, GorillaIK __0 )
		{
			var list = __instance.ikList;
			if ( list.Contains( __0 ) )
				return false;
			if ( list.Count < GorillaIKMgr.MaxSize )
				return true;

			if ( !__0.myRig || !__0.myRig.isOfflineVRRig )
			{
				Bench( __0 );
				return false;
			}

			var last = list[list.Count - 1];
			swapping = true;
			__instance.DeregisterIK( last );
			swapping = false;
			Bench( last );
			return true;
		}
	}

	[HarmonyPatch( typeof( GorillaIKMgr ), nameof( GorillaIKMgr.DeregisterIK ) )]
	static class IkOut
	{
		static void Postfix( GorillaIKMgr __instance, GorillaIK __0 )
		{
			if ( swapping )
				return;
			Benched.Remove( __0 );
			var list = __instance.ikList;
			while ( Benched.Count > 0 && list.Count < GorillaIKMgr.MaxSize )
			{
				var ik = Benched[0];
				Benched.RemoveAt( 0 );
				if ( ik && ik.isActiveAndEnabled && !list.Contains( ik ) )
				{
					__instance.RegisterIK( ik );
					return;
				}
			}
		}
	}

	[HarmonyPatch]
	static class Spawn
	{
		static IEnumerable<MethodBase> TargetMethods() => new[]
		{
			Method( typeof( VRRigSerializer ), nameof( VRRigSerializer.OnSpawnSetupCheck ) ),
			Method( typeof( VrrigReliableSerializer ), nameof( VrrigReliableSerializer.OnSpawnSetupCheck ) ),
		};

		[HarmonyPriority( Priority.First )]
		static bool Prefix( PhotonMessageInfoWrapped __0, MethodBase __originalMethod ) => Nuh.Ok( __0.senderID,
			__originalMethod.DeclaringType == typeof( VRRigSerializer ) ? "spawn" : "spawn reliable", 2, 6 );
	}

	[HarmonyPatch( typeof( PhotonNetwork ), nameof( PhotonNetwork.OnSerializeRead ) )]
	static class ViewOwner
	{
		[HarmonyPriority( Priority.Low )]
		static bool Prefix( object[] __0, Player __1, bool __runOriginal )
		{
			if ( !__runOriginal )
				return false;
			if ( __1 == null || Nuh.IsMe( __1.ActorNumber ) )
				return true;
			if ( __0 is not { Length: > 0 } || __0[0] is not int id )
				return false;

			var view = PhotonNetwork.GetPhotonView( id );
			if ( view == null )
				return true;

			var actor = __1.ActorNumber;
			var locked = view.OwnershipTransfer == OwnershipOption.Fixed;
			var host = view.IsRoomView && __1.IsMasterClient;
			if ( actor == view.OwnerActorNr || actor == view.ControllerActorNr || host )
				return true;
			if ( view.OwnerActorNr <= 0 && view.ControllerActorNr <= 0 && ( !locked || actor == view.CreatorActorNr ) )
				return true;
			return Nope( actor, "not their view", view.IsRoomView || !locked ? 0 : 1 );
		}
	}

	[HarmonyPatch( typeof( GameEntityManager ), "UpdateAuthority" )]
	static class EntityAuth
	{
		static readonly List<(int, VRRig)> Pulled = new( 32 );

		static void Prefix( GameEntityManager __instance, List<VRRig> __0 )
		{
			Pulled.Clear();
			if ( __0 == null || !PhotonNetwork.InRoom || !__instance.IsAuthority() )
				return;
			for ( var i = __0.Count - 1; i >= 0; i-- )
			{
				var rig = __0[i];
				if ( !rig || rig.isOfflineVRRig || !Nuh.Cooked( RigActor( rig ) ) )
					continue;
				Pulled.Add( ( i, rig ) );
				__0.RemoveAt( i );
			}
		}

		static Exception Finalizer( Exception __exception, List<VRRig> __0 )
		{
			for ( var i = Pulled.Count - 1; i >= 0; i-- )
			{
				var (at, rig) = Pulled[i];
				__0.Insert( Math.Min( at, __0.Count ), rig );
			}
			Pulled.Clear();
			return __exception;
		}
	}

	[HarmonyPatch( typeof( VRRig ), nameof( VRRig.RemoteRigUpdate ) )]
	static class RemoteRig
	{
		static void Prefix( bool ___isOfflineVRRig, NetPlayer ___creator, ref float ___nativeScale,
			ref float ___scaleMultiplier, out int __state )
		{
			__state = OwnerOf( ___isOfflineVRRig, ___creator );
			if ( Nuh.IsMe( __state ) )
				return;
			if ( !( ___nativeScale >= 0.1f && ___nativeScale <= 10f ) )
				___nativeScale = 1f;
			var size = ___scaleMultiplier * ___nativeScale;
			if ( !( size >= 0.0001f && size <= 100f ) )
				___scaleMultiplier = 1f;
		}

		static Exception Finalizer( Exception __exception, int __state, ref Vector3 ___jobPos,
			ref Quaternion ___jobRotation )
		{
			if ( Nuh.IsMe( __state ) )
				return __exception;
			___jobPos = new( ClampPos( ___jobPos.x ), ClampPos( ___jobPos.y ), ClampPos( ___jobPos.z ) );
			if ( !RotOk( ___jobRotation ) )
				___jobRotation = Quaternion.identity;
			return Catch( __exception, __state, "remote rig update" );
		}
	}

	[HarmonyPatch( typeof( VRRig ), "IWrappedSerializable.OnSerializeRead" )]
	static class Pose
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( PhotonStream __0, PhotonMessageInfo __1, NetPlayer ___creator, bool ___isOfflineVRRig )
		{
			if ( Skip( __0, __1, out var who ) )
				return true;
			if ( !Nuh.OkMove( who, "pose", 180, 300 ) )
				return false;
			var owner = Actor( ___creator );
			if ( ___isOfflineVRRig || ( owner > 0 && owner != who ) )
				return false;
			return PoseOk( new( __0 ) ) || Nope( who, "bad pose", 4 );
		}
	}

	[HarmonyPatch( typeof( VRRigReliableState ), "IWrappedSerializable.OnSerializeRead" )]
	static class Held
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( PhotonStream __0, PhotonMessageInfo __1, BodyDockPositions ___bDock,
			bool ___isOfflineVRRig )
		{
			if ( Skip( __0, __1, out var who ) )
				return true;
			if ( ___isOfflineVRRig || !Nuh.Ok( who, "held", 60, 100 ) || !___bDock )
				return false;
			var owner = RigActor( ___bDock.myRig );
			var all = ___bDock._allObjects;
			if ( ( owner > 0 && owner != who ) || all == null )
				return false;
			return HeldOk( new( __0 ), all.Length ) || Nope( who, "bad held items", 4 );
		}
	}

	[HarmonyPatch( typeof( RigOwnedTransformView ), nameof( RigOwnedTransformView.OnPhotonSerializeView ) )]
	static class SlideView
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( PhotonStream __0, PhotonMessageInfo __1, bool ___m_SynchronizePosition,
			bool ___m_SynchronizeRotation, bool ___m_SynchronizeScale )
		{
			if ( Skip( __0, __1, out var who ) )
				return true;
			if ( __1.photonView.Owner != __1.Sender )
				return false;
			var ok = SlideOk( __0, __1, ___m_SynchronizePosition, ___m_SynchronizeRotation,
				___m_SynchronizeScale, out var count );
			return Toy( __0, who, count, ok );
		}
	}

	[HarmonyPatch( typeof( GorillaNetworkTransform ), nameof( GorillaNetworkTransform.ReadDataPUN ) )]
	static class NetSlide
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( PhotonStream __0, PhotonMessageInfo __1, bool ___respectOwnership,
			bool ___m_SynchronizePosition, bool ___m_SynchronizeRotation, bool ___m_SynchronizeScale )
		{
			if ( Skip( __0, __1, out var who ) )
				return true;
			if ( ___respectOwnership && __1.photonView.Owner != __1.Sender )
				return false;
			var ok = SlideOk( __0, __1, ___m_SynchronizePosition, ___m_SynchronizeRotation,
				___m_SynchronizeScale, out var count );
			return Skim( __0, who, count, ok, true, "bad net transform" );
		}
	}

	[HarmonyPatch( typeof( RigOwnedRigidbodyView ), "OnPhotonSerializeView" )]
	static class BodyView
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( PhotonStream __0, PhotonMessageInfo __1, bool ___m_SynchronizeVelocity,
			bool ___m_SynchronizeAngularVelocity )
		{
			if (Skip(__0, __1, out var who))
				return true;
			if (__1.photonView.Owner != __1.Sender)
				return false;
			var r = new Reader( __0 );
			var ok = MoveOk(ref r, __1, true, ___m_SynchronizeVelocity) &&
				( !___m_SynchronizeAngularVelocity || r.Vec( 1000f ) ) && r.Is<bool>();
			var count = 3 + ( ___m_SynchronizeVelocity ? 1 : 0 ) + ( ___m_SynchronizeAngularVelocity ? 1 : 0 );
			return Toy(__0, who, count, ok);
		}
	}

	[HarmonyPatch( typeof( RCCosmeticNetworkSync ), nameof( RCCosmeticNetworkSync.OnPhotonSerializeView ) )]
	static class RcCar
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( PhotonStream __0, PhotonMessageInfo __1 )
		{
			if (Skip(__0, __1, out var who))
				return true;
			if (__1.photonView.Owner != __1.Sender)
				return false;
			var r = new Reader( __0 );
			var ok = r.Next() is byte mode && mode <= 4 && r.Vec( 2048f ) && r.Next() is int bits &&
				CarRot( bits ) && r.Is<byte>() && r.Is<byte>() && r.Is<byte>();
			return Toy(__0, who, 6, ok);
		}
	}

	[HarmonyPatch( typeof( WorldShareableItem ), nameof( WorldShareableItem.ReadDataPUN ) )]
	static class Shareable
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( PhotonStream __0, PhotonMessageInfo __1 )
		{
			if ( Skip( __0, __1, out var who ) )
				return true;
			var r = new Reader( __0 );
			var ok = r.Next() is int slot && (uint)slot <= 128 && ( slot & ( slot - 1 ) ) == 0 && r.Is<int>();
			return Skim( __0, who, 2, ok, Nuh.OkQuiet( who, "sharing", 600, 900 ), "bad shareable" );
		}
	}

	[HarmonyPatch( typeof( GliderHoldable ), nameof( GliderHoldable.ReadDataPUN ) )]
	static class Glider
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( PhotonStream __0, PhotonMessageInfo __1, RequestableOwnershipGuard ___ownershipGuard )
		{
			if ( Skip( __0, __1, out var who ) )
				return true;
			if ( !___ownershipGuard || Actor( ___ownershipGuard.actualOwner ) != who )
				return false;
			var r = new Reader( __0 );
			var ok = r.Slot( int.MaxValue ) && r.Is<bool>() && r.Is<byte>() && r.Is<byte>() &&
				r.Vec( 2048f ) && r.Rot();
			return Toy( __0, who, 6, ok );
		}
	}

	[HarmonyPatch( typeof( TransferrableObject ), nameof( TransferrableObject.SpawnTransferableObjectViews ) )]
	static class ItemSpawn
	{
		static bool Prefix( VRRig ___ownerRig, BodyDockPositions.DropPositions ___storedZone,
			WorldShareableItem ___worldShareableInstance )
		{
			var back = ___storedZone == BodyDockPositions.DropPositions.LeftBack ||
				___storedZone == BodyDockPositions.DropPositions.RightBack;
			if ( back || ___worldShareableInstance )
				return true;
			var who = RigActor( ___ownerRig );
			return Nuh.IsMe( who ) || Nope( who, "bad share slot", 1 );
		}

		static Exception Finalizer( Exception __exception, VRRig ___ownerRig )
		{
			return Catch( __exception, RigActor( ___ownerRig ), "item spawn" );
		}
	}

	[HarmonyPatch( typeof( SnowballThrowable ), nameof( SnowballThrowable.ProjectileHash ), MethodType.Getter )]
	static class Snowball
	{
		static void Prefix( bool ___isOfflineRig, bool ___randomModelSelection,
			List<RandomProjectileThrowable> ___localModels, ref int ___randModelIndex )
		{
			if ( ___isOfflineRig || !___randomModelSelection )
				return;
			if ( ___randModelIndex >= ( ___localModels?.Count ?? 0 ) )
				___randModelIndex = -1;
		}

		static Exception Finalizer( Exception __exception, VRRig ___targetRig ) =>
			Catch( __exception, RigActor( ___targetRig ), "snowball hash" );
	}
	[HarmonyPatch]
	static class Modes
	{
		static readonly Dictionary<Type, string> Names = new();

		static IEnumerable<MethodBase> TargetMethods()
		{
			var args = new[] { typeof( PhotonStream ), typeof( PhotonMessageInfo ) };
			var types = new[]
			{
				typeof( GorillaTagManager ), typeof( GorillaFreezeTagManager ), typeof( GorillaTagCompetitiveManager ),
				typeof( GorillaPropHuntGameManager ), typeof( SuperInfectionGame ), typeof( GorillaHuntManager ),
				typeof( GorillaPaintbrawlManager ),
			};
			foreach ( var t in types ) {
				Names[t] = t.Name;
				yield return DeclaredMethod( t, nameof( GorillaGameManager.OnSerializeRead ), args );
			}
		}

		[HarmonyPriority( Priority.First )]
		static bool Prefix( object __instance, PhotonStream __0, PhotonMessageInfo __1, MethodBase __originalMethod,
			out bool __state )
		{
			var type = __originalMethod.DeclaringType;
			__state = type != __instance.GetType() && Names.ContainsKey( __instance.GetType() );
			if ( __state || Skip( __0, __1, out var who ) )
				return true;

			var mode = Names[type];
			if ( !Nuh.Ok( who, mode, 180, 300 ) )
				return false;
			var r = new Reader( __0 );
			if ( mode == "GorillaFreezeTagManager" )
				r.Lobby = PhotonNetwork.CurrentRoom;
			if ( !GameOk( ref r, mode ) )
				return Nope( who, "bad game mode data", 4 );
			return !r.Ghosty;
		}

		static Exception Finalizer( Exception __exception, PhotonStream __0, PhotonMessageInfo __1, bool __state )
		{
			if ( __state )
				return __exception;
			return ReadCatch( __exception, __0, __1 );
		}
	}

	[HarmonyPatch( typeof( Player ), nameof( Player.InternalCacheProperties ) )]
	static class PlayerProps
	{
		static bool Prefix( Player __instance, Hashtable __0 )
		{
			if ( __instance.IsLocal )
				return true;
			if ( !NameOk( __instance.NickName ) )
				__instance.NickName = BadName;
			if ( __0 == null || ReferenceEquals( __0, __instance.CustomProperties ) )
				return true;

			var key = ActorProperties.PlayerName;
			if ( __0.ContainsKey( key ) && !NameOk( __0[key] as string ) )
				__0[key] = BadName;
			if ( __0.ContainsKey( ActorProperties.IsInactive ) && __0[ActorProperties.IsInactive] is not bool )
				__0.Remove( ActorProperties.IsInactive );

			var real = __instance.UserId;
			var next = __0.ContainsKey( ActorProperties.UserId ) ? __0[ActorProperties.UserId] : real;
			if ( next is not string { Length: > 0 and <= 256 } id ||
				( !string.IsNullOrEmpty( real ) && id != real ) )
				__0.Remove( ActorProperties.UserId );

			CleanProps( __0, __instance.CustomProperties, false );
			return true;
		}

		static Exception Finalizer( Exception __exception, Player __instance ) =>
			__instance.IsLocal ? __exception : Nuh.Eat( __exception, "player props" );
	}

	[HarmonyPatch( typeof( LoadBalancingClient ), nameof( LoadBalancingClient.ReadoutProperties ) )]
	static class RoomProps
	{
		static void Prefix(LoadBalancingClient __instance, Hashtable __0)
		{
			if (__0 == null || __instance.CurrentRoom == null)
				return;
			if (__0[GamePropertyKey.PlayerCount] is int count) {
				if ((uint)count <= 255)
					__0[GamePropertyKey.PlayerCount] = (byte)count;
				else
					__0.Remove(GamePropertyKey.PlayerCount);
			}
			CleanProps(__0, __instance.CurrentRoom.CustomProperties, true);
		}
	}

	[HarmonyPatch( typeof( SubscriptionGifting.PropertyListener ),
		nameof( SubscriptionGifting.PropertyListener.OnPlayerPropertiesUpdate ) )]
	static class Gift
	{
		static bool Prefix( Player __0, Hashtable __1 )
		{
			if ( __0 == null || __0.IsLocal )
				return true;
			if ( __1 == null || Nuh.Cooked( __0.ActorNumber ) )
				return false;
			return !__1.TryGetValue( "giftDeploy", out var gift ) || gift != null ||
				Nuh.OkQuiet( __0.ActorNumber, "gifts", 5, 12 );
		}

		static Exception Finalizer( Exception __exception, Player __0 ) =>
			__0 == null || __0.IsLocal ? __exception : Nuh.Eat( __exception, "gift prop" );
	}

	[HarmonyPatch( typeof( GorillaPlayerCounter ), "Update" )]
	static class Teams
	{
		static bool Prefix()
		{
			var players = PhotonNetwork.CurrentRoom?.Players;
			if ( players == null )
				return true;
			foreach ( var pair in players )
				if ( pair.Value?.CustomProperties?["isRedTeam"] is not bool )
					return false;
			return true;
		}

		static Exception Finalizer( Exception __exception )
		{
			if ( __exception is NullReferenceException or InvalidCastException )
				return Nuh.Eat( __exception, "team count" );
			return __exception;
		}
	}

	[HarmonyPatch( typeof( VRRig ), "NormalizeName" )]
	static class NameTag
	{
		static bool Prefix( NetPlayer ___creator, string __1, ref string __result )
		{
			if ( Nuh.IsMe( Actor( ___creator ) ) || NameOk( __1 ) )
				return true;
			__result = BadName;
			return false;
		}

		static Exception Finalizer( Exception __exception, NetPlayer ___creator, ref string __result )
		{
			if ( __exception == null || Nuh.IsMe( Actor( ___creator ) ) )
				return __exception;
			__result = BadName;
			return Nuh.Eat( __exception, "name tag" );
		}
	}

	[HarmonyPatch( typeof( VRRig ), "IUserCosmeticsCallback.OnGetUserCosmetics" )]
	static class Closet
	{
		static bool Prefix( NetPlayer ___creator, string __0, ref bool __result, out long __state )
		{
			__state = 0;
			var who = ___creator?.ActorNumber ?? 0;
			if ( Nuh.IsMe( who ) || __0 == "BANNED" )
				return true;
			if ( __0 == null || __0.Length > 4194304 || !Nuh.OkQuiet( who, "closet", 2, 8 ) ) {
				__result = true;
				return false;
			}
			__state = Stopwatch.GetTimestamp();
			return true;
		}

		static Exception Finalizer( Exception __exception, long __state, NetPlayer ___creator, ref bool __result )
		{
			if ( __state == 0 )
				return __exception;
			Nuh.Charge( Actor( ___creator ), ( Stopwatch.GetTimestamp() - __state ) / (double)Stopwatch.Frequency );
			if ( __exception == null )
				return null;
			__result = true;
			return Nuh.Eat( __exception, "cosmetics load" );
		}
	}

	[HarmonyPatch]
	static class Finalizers
	{
		[HarmonyFinalizer, HarmonyPatch( typeof( VRRigSerializer ), nameof( VRRigSerializer.OnSpawnSetupCheck ) )]
		[HarmonyPatch( typeof( VrrigReliableSerializer ), nameof( VrrigReliableSerializer.OnSpawnSetupCheck ) )]
		[HarmonyPatch( typeof( VRRigSerializer ), nameof( VRRigSerializer.OnSuccesfullySpawned ) )]
		static Exception Spawned( Exception __exception, PhotonMessageInfoWrapped __0 ) =>
			Catch( __exception, __0.senderID, "rig spawn" );

		[HarmonyFinalizer, HarmonyPatch( typeof( VRRig ), "IWrappedSerializable.OnSerializeRead" )]
		[HarmonyPatch( typeof( VRRigReliableState ), "IWrappedSerializable.OnSerializeRead" )]
		[HarmonyPatch( typeof( RigOwnedTransformView ), nameof( RigOwnedTransformView.OnPhotonSerializeView ) )]
		[HarmonyPatch( typeof( GorillaNetworkTransform ), nameof( GorillaNetworkTransform.ReadDataPUN ) )]
		[HarmonyPatch( typeof( RigOwnedRigidbodyView ), nameof( RigOwnedRigidbodyView.OnPhotonSerializeView ) )]
		[HarmonyPatch( typeof( RCCosmeticNetworkSync ), nameof( RCCosmeticNetworkSync.OnPhotonSerializeView ) )]
		[HarmonyPatch( typeof( WorldShareableItem ), nameof( WorldShareableItem.ReadDataPUN ) )]
		[HarmonyPatch( typeof( GliderHoldable ), nameof( GliderHoldable.ReadDataPUN ) )]
		static Exception Read( Exception __exception, PhotonStream __0, PhotonMessageInfo __1 ) =>
			ReadCatch( __exception, __0, __1 );

		[HarmonyFinalizer, HarmonyPatch( typeof( VRRig ), nameof( VRRig.PostTick ) )]
		static Exception Tick( Exception __exception, bool ___isOfflineVRRig, NetPlayer ___creator ) =>
			Catch( __exception, OwnerOf( ___isOfflineVRRig, ___creator ), "rig tick" );

		[HarmonyFinalizer, HarmonyPatch( typeof( BodyDockPositions ), nameof( BodyDockPositions.ItemPositionInUse ) )]
		static Exception Pocket( Exception __exception, VRRig ___myRig ) =>
			Catch( __exception, RigActor( ___myRig ), "item slot check" );

		[HarmonyFinalizer, HarmonyPatch( typeof( RoomControls ), nameof( RoomControls.ReconcileRoomProperties ) )]
		[HarmonyPatch( typeof( ScheduledEventManager ), "Photon.Realtime.IInRoomCallbacks.OnRoomPropertiesUpdate" )]
		static Exception Lobby( Exception __exception ) => Nuh.Eat( __exception, "room props" );
	}

	[HarmonyPatch]
	static class Outfit
	{
		[HarmonyPrefix, HarmonyPatch(typeof(VRRigSerializer), nameof(VRRigSerializer.RPC_InitializeNoobMaterial))]
		static bool Paint(ref float __0, ref float __1, ref float __2, PhotonMessageInfo __3)
		{
			var ok = Nuh.Finite(__0) && Nuh.Finite(__1) && Nuh.Finite(__2);
			if (!Check(__3, "paint", 12, 30, ok, "bad color"))
				return false;
			__0 = Mathf.Clamp01(__0);
			__1 = Mathf.Clamp01(__1);
			__2 = Mathf.Clamp01(__2);
			return true;
		}

		[HarmonyPrefix, HarmonyPatch(typeof(VRRigSerializer), nameof(VRRigSerializer.RPC_UpdateNativeSize))]
		static bool Size(float __0, PhotonMessageInfo __1) =>
			Check(__1, "rig size", 6, 12, __0 >= 0.1f && __0 <= 10f, "bad size");

		[HarmonyPrefix, HarmonyPatch( typeof( VRRigSerializer ), nameof( VRRigSerializer.RPC_RequestCosmetics ) )]
		static bool Ask( PhotonMessageInfo __0 ) => Rate( __0, "asking for fits", 5, 16 );

		[HarmonyPrefix, HarmonyPatch( typeof( VRRigSerializer ), nameof( VRRigSerializer.RPC_HideAllCosmetics ) )]
		static bool Hide( PhotonMessageInfo __0 ) => Rate( __0, "fits", 10, 24 );

		[HarmonyPrefix]
		[HarmonyPatch( typeof( VRRigSerializer ), nameof( VRRigSerializer.RPC_UpdateCosmeticsWithTryonPacked ) )]
		static bool Fit( int[] __0, int[] __1, PhotonMessageInfo __3 ) =>
			Check( __3, "fits", 10, 24, FitOk( __0 ) && FitOk( __1 ), "bad fit" );

		[HarmonyPrefix, HarmonyPatch( typeof( VRRig ), nameof( VRRig.UpdateCosmeticsWithTryon ),
			new[] { typeof( string[] ), typeof( string[] ), typeof( bool ), typeof( PhotonMessageInfoWrapped ) } )]
		static bool OldFit( string[] __0, string[] __1, PhotonMessageInfoWrapped __3 )
		{
			var who = __3.senderID;
			if ( Nuh.IsMe( who ) )
				return true;
			if ( !Nuh.Ok( who, "fits", 10, 24 ) )
				return false;
			if ( __0 == null || __1 == null || __0.Length != 35 || __1.Length != 35 )
				return Nope( who, "bad fit slots", 3 );
			for ( var i = 0; i < 35; i++ )
				if ( __0[i]?.Length > 256 || __1[i]?.Length > 256 )
					return Nope( who, "fit name too long", 3 );
			return true;
		}

		[HarmonyPrefix]
		[HarmonyPatch( typeof( VRRigSerializer ), nameof( VRRigSerializer.RPC_UpdateCosmeticsWithCollectablesPacked ) )]
		static bool Stash( int[] __0, PhotonMessageInfo __1 )
		{
			var ok = __0 == null || ( __0.Length <= 96 && __0.Length % 3 == 0 );
			for ( var i = 0; ok && __0 != null && i < __0.Length; i += 3 )
				ok = StashOk( __0[i], __0[i + 1] );
			return Check( __1, "stash", 12, 30, ok, "bad stash" );
		}

		[HarmonyPrefix]
		[HarmonyPatch( typeof( VRRigSerializer ), nameof( VRRigSerializer.RPC_SetCollectionCycleIndex ) )]
		static bool Cycle( int[] __0, PhotonMessageInfo __1 ) =>
			Check( __1, "stash cycle", 30, 60, __0?.Length == 3 && StashOk( __0[0], __0[1] ), "bad stash cycle" );

		[HarmonyPrefix]
		[HarmonyPatch( typeof( VRRigSerializer ), nameof( VRRigSerializer.RPC_BroadcastSubCosmeticSignal ) )]
		static bool Ping( int[] __0, PhotonMessageInfo __1 ) =>
			Check( __1, "sub signal", 40, 80, __0?.Length == 2 && (uint)__0[0] < MaxFit, "bad sub signal" );
	}
}

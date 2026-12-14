using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GorillaNetworking;
using Photon.Realtime;
using Photon.Pun;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using JoinType = GorillaNetworking.JoinType;

namespace NuhUh;

public static class RefDoSmth
{
	class Rejoin
	{
		public string Code;
		public int Region;
		public int Tries;
		public JoinType Join;
		public GorillaNetworkJoinTrigger Trigger;
		public RoomConfig Config;
		public Task Pending;
		public double NextAt;
		public double WaitUntil;
		public double Deadline;
		public double JoinedAt;
		public bool InRoom;
	}

	const long HeapJump = 256L << 20;
	const long AllocJump = 768L << 20;

	static readonly AsyncLocal<Rejoin> Joining = new();
	static readonly HashSet<string> Burnt = new();
	static readonly Queue<double> Recent = new();
	static Rejoin cur;
	static AsyncOperation unload;
	static bool nah;
	static bool leaving;
	static int dupes;
	static int evs;
	static int frames;
	static int bad;
	static double lastFrame;
	static double lastTick;
	static double graceUntil;
	static double nextUnload;
	static double spikeAt;
	static double shakyAt = double.MinValue;
	static long lastHeap;
	static long lastAlloc;
	static long heap0;
	static long alloc0;

	public static void Init()
	{
		var net = typeof( NetworkSystemPUN );
		var pnc = typeof( PhotonNetworkController );
		Debug.unityLogger.logHandler = new Hush { old = Debug.unityLogger.logHandler };
		Patch( typeof( MonkeAgent ), nameof( MonkeAgent.LogErrorCount ), nameof( CapErrors ) );
		Patch( typeof( MonkeAgent ), nameof( MonkeAgent.ShouldDisconnectFromRoom ), nameof( KeepRoom ), true );
		Patch( net, nameof( NetworkSystemPUN.TryCreateRoom ), nameof( CreateRoom ) );
		Patch( net, nameof( NetworkSystemPUN.ConnectToRoom ), nameof( Connect ) );
		Patch( net, nameof( NetworkSystemPUN.ReturnToSinglePlayer ), nameof( Drop ) );
		Patch( net, nameof( NetworkSystemPUN.JoinFriendsRoom ), nameof( OtherJoin ) );
		Patch( pnc, nameof( PhotonNetworkController.AttemptToJoinSpecificRoomAsync ), nameof( OtherJoin ) );
		Patch( pnc, nameof( PhotonNetworkController.AttemptToJoinPublicRoom ), nameof( OtherJoin ) );
		Patch( pnc, nameof( PhotonNetworkController.AttemptToJoinRankedPublicRoom ), nameof( OtherJoin ) );
		Patch( pnc, nameof( PhotonNetworkController.AttemptToFollowIntoPub ), nameof( OtherJoin ) );
		Patch( net, "OnJoinedRoom", nameof( Joined ) );
		Patch( net, "OnDisconnected", nameof( Disconnected ) );
		Patch( net, "OnJoinRoomFailed", nameof( JoinFailed ) );
		lastFrame = Nuh.Now;
		var go = new GameObject( "NuhUh.Babysitter" ) { hideFlags = HideFlags.HideAndDontSave };
		Object.DontDestroyOnLoad( go );
		go.AddComponent<Ticker>();
	}

	static void Patch( Type type, string name, string mine, bool post = false )
	{
		var m = new HarmonyMethod( typeof( RefDoSmth ), mine );
		try { Plugin.H.Patch( AccessTools.Method( type, name ), post ? null : m, post ? m : null ); }
		catch ( Exception e ) { Disable( $"patch failed {name}: " + e.Message ); }
	}

	internal static void Count( int actor )
	{
		if ( actor > 0 && actor != Nuh.MyNumber )
			Interlocked.Increment( ref evs );
	}
	static double Backoff( int tries ) => 5.0 * Math.Pow( 3, tries );
	static void Drop() => cur = null;

	static void Disable( string why )
	{
		cur = null;
		if ( nah )
			return;
		nah = true;
		Nuh.Yap( "rejoin off", "rejoin off for this session, " + why );
	}

	static void Burn( string code )
	{
		if ( Burnt.Count < 256 )
			Burnt.Add( code );
		cur = null;
	}


	static void CapErrors( ref int ___logErrorCount, int ___logErrorMax )
	{
		if (___logErrorCount >= ___logErrorMax)
			___logErrorCount = ___logErrorMax - 1;
	}

	static void KeepRoom( ref bool __result, string ____suspiciousReason )
	{
		if (__result && ____suspiciousReason.Contains("too many players")
			&& PhotonNetwork.CurrentRoom is { PublishUserId: true })
			__result = false;
	}

	static bool Fail( ref Task<NetJoinResult> result )
	{
		result = Task.FromResult(NetJoinResult.Failed_Other);
		return false;
	}

	static bool CreateRoom( object __1, ref Task<NetJoinResult> __result ) =>
		__1 == null || !ReferenceEquals(Joining.Value?.Config, __1) || Fail(ref __result);

	static bool Connect( string __0, RoomConfig __1, ref int __2, ref Task<NetJoinResult> __result )
	{
		var s = Joining.Value;
		if (s == null)
		{
			if (cur?.InRoom != true || cur.Code != __0)
				Drop();
			return true;
		}
		if (nah || s != cur || s.Code != __0 || s.InRoom || s.Config != null || Nuh.Now > s.Deadline)
			return Fail(ref __result);
		s.Config = __1;
		__2 = s.Region;
		return true;
	}

	static void OtherJoin()
	{
		if ( Joining.Value == null && cur?.InRoom == false )
			Drop();
	}

	static void Joined( NetworkSystemPUN __instance )
	{
		var room = PhotonNetwork.CurrentRoom;
		var pnc = PhotonNetworkController.Instance;
		var s = cur;
		Reset();
		dupes = 0;
		if ( nah || string.IsNullOrEmpty( room?.Name ) || PhotonNetwork.OfflineMode )
		{
			Drop();
			return;
		}
		if ( s == null || s.Code != room.Name || s.Config == null )
			s = new Rejoin { Code = room.Name, Trigger = pnc.currentJoinTrigger };
		else if ( room.IsVisible && s.Trigger != null )
			pnc.currentJoinTrigger = s.Trigger;
		s.Region = __instance.currentRegionIndex;
		s.Join = room.IsVisible ? JoinType.FriendStationPublic : JoinType.Solo;
		s.InRoom = true;
		s.Config = null;
		s.Pending = null;
		s.JoinedAt = Nuh.Now;
		cur = s;
	}

	static void Disconnected( DisconnectCause __0 )
	{
		var s = cur;
		var now = Nuh.Now;
		var timeout = __0 is DisconnectCause.ClientTimeout or DisconnectCause.ServerTimeout;
		if ( s == null )
			return;
		if ( !s.InRoom )
		{
			if ( __0 is DisconnectCause.InvalidAuthentication or DisconnectCause.CustomAuthenticationFailed
				or DisconnectCause.AuthenticationTicketExpired )
				Disable( $"login refused {__0}" );
			else if ( !timeout && __0 is not ( DisconnectCause.DisconnectByClientLogic
				or DisconnectCause.ExceptionOnConnect or DisconnectCause.DnsExceptionOnConnect
				or DisconnectCause.Exception ) )
				Drop();
			return;
		}

		var iffy = now - shakyAt < 30 || now - lastFrame >= 1 || Nuh.Pressure >= 0.3f || leaving
			|| Packets.Flood;
		var looping = s.Tries > 0 && now - s.JoinedAt < 60;
		if ( __0 == DisconnectCause.Exception || timeout && ( iffy || looping ) )
			Burn( s.Code );
		else if ( nah || !timeout || RoomSystem.IsVStumpRoom || s.Tries >= 3 || Burnt.Contains( s.Code ) )
			Drop();
		else
		{
			s.InRoom = false;
			s.Deadline = now + 150;
			s.NextAt = now + Backoff( s.Tries );
		}
	}

	static void JoinFailed( short __0 )
	{
		var s = cur;
		if ( s?.Config == null || __0 is ErrorCode.GameFull or ErrorCode.ServerFull )
			return;
		if ( __0 is ErrorCode.GameClosed or ErrorCode.GameDoesNotExist )
			Drop();
		else if ( __0 is not ( ErrorCode.JoinFailedPeerAlreadyJoined or ErrorCode.JoinFailedFoundActiveJoiner ) )
			Disable( "join failed " + __0 );
		else if ( dupes++ > 0 || s.Tries >= 3 )
			Disable( "still in the room on the server" );
		else
			s.WaitUntil = Nuh.Now + 20;
	}

	static void Done( NetJoinResult r )
	{
		var s = Joining.Value;
		if ( s == null || s != cur || s.InRoom )
			return;
		if ( s.Tries >= 3 )
			Drop();
		else
			s.NextAt = Nuh.Now + Backoff( s.Tries );
	}

	static void Retry( double now )
	{
		var s = cur;
		var net = NetworkSystem.Instance;
		var pnc = PhotonNetworkController.Instance;
		if ( s == null || s.InRoom )
			return;
		if ( nah || now > s.Deadline || RoomSystem.IsVStumpRoom || Burnt.Contains( s.Code ) )
		{
			Drop();
			return;
		}
		if ( s.Pending != null )
		{
			if ( !s.Pending.IsCompleted )
				return;
			if ( s.Pending.Exception != null || s.Pending.IsCanceled || s.Config == null || s.Tries >= 3 )
			{
				Drop();
				return;
			}
			s.Pending = null;
			s.Config = null;
		}
		if ( now < s.NextAt || now < s.WaitUntil || PhotonNetwork.NetworkClientState != ClientState.Disconnected
			|| !pnc.isActiveAndEnabled || net.netState != NetSystemState.Idle )
			return;
		if ( pnc.deferredJoin || net.groupJoinInProgress )
		{
			Drop();
			return;
		}

		while ( Recent.Count > 0 && now - Recent.Peek() > 1800 )
			Recent.Dequeue();
		if ( Recent.Count >= 4 )
		{
			Nuh.Yap( "rejoin cap", "too many rejoins, staying offline" );
			Drop();
			return;
		}
		Recent.Enqueue( now );
		s.Tries++;
		Joining.Value = s;
		var task = pnc.AttemptToJoinSpecificRoomAsync( s.Code, s.Join, Done, s.Region );
		Joining.Value = null;
		if ( !s.InRoom )
			s.Pending = task;
	}

	static void Reset()
	{
		Interlocked.Exchange( ref evs, 0 );
		bad = 0;
		frames = 0;
		leaving = false;
		lastHeap = 0;
		lastAlloc = 0;
		spikeAt = 0;
		lastTick = Nuh.Now;
		graceUntil = lastTick + 10;
	}

	static bool Flooded( double now, double gap )
	{
		var n = Interlocked.Exchange( ref evs, 0 );
		var flood = gap < 10 && ( n >= 4000 * gap || Packets.Flood );
		var slow = Nuh.Pressure >= 0.35f || gap / Math.Max( 1, frames ) >= 1.0 / 30;
		if ( leaving )
			return true;
		if ( flood )
			shakyAt = now;
		bad = flood && slow ? bad + 1 : 0;
		if ( bad < 3 )
			return false;
		Burn( PhotonNetwork.CurrentRoom.Name );
		bad = 0;
		leaving = true;
		NetworkSystem.Instance.ReturnToSinglePlayer().ContinueWith( t => Nuh.Eat( t.Exception.GetBaseException(),
			"leave" ), TaskContinuationOptions.OnlyOnFaulted );
		Nuh.Yap( "left flood", "left, room was flooding" );
		return true;
	}

	static void CheckMem(double now)
	{
		var heap = GC.GetTotalMemory(false);
		var alloc = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
		if (spikeAt == 0 && lastHeap > 0 && (heap - lastHeap > HeapJump || alloc - lastAlloc > AllocJump))
		{
			spikeAt = now;
			heap0 = lastHeap;
			alloc0 = lastAlloc;
		}
		lastHeap = heap;
		lastAlloc = alloc;
		if (spikeAt == 0 || now - spikeAt < 2)
			return;

		var chonk = heap - heap0 > HeapJump || alloc - alloc0 > AllocJump;
		var loading = SceneManager.sceneCount != SceneManager.loadedSceneCount || CustomMapLoader.IsLoading();
		if (!chonk || now - spikeAt > 10 || loading)
			spikeAt = 0;
		if (spikeAt == 0 || now < graceUntil || now < nextUnload || unload is { isDone: false })
			return;
		spikeAt = 0;
		nextUnload = now + 300;
		var bozo = Nuh.Fatty(out var share);
		if (bozo > 0 && share >= 0.6f && Nuh.Spent(bozo) >= 0.1)
			Nuh.Bonk(bozo, "ram spike", 8);
		unload = Resources.UnloadUnusedAssets();
	}

	class Ticker : MonoBehaviour
	{
		void OnApplicationQuit()
		{
			nah = true;
			Drop();
		}

		void Update()
		{
			var now = Nuh.Now;
			var gap = now - lastFrame;
			var online = PhotonNetwork.InRoom && !PhotonNetwork.OfflineMode;
			lastFrame = now;
			if ( online && ( gap >= 1 || Nuh.Pressure >= 0.3f ) )
				shakyAt = now;
			Retry( now );
			if ( !online )
			{
				if ( leaving || lastHeap != 0 || evs != 0 || frames != 0 || bad != 0 )
					Reset();
				return;
			}
			frames++;
			if ( now - lastTick < 1 )
				return;
			if ( !Flooded( now, now - lastTick ) )
				CheckMem( now );
			lastTick = now;
			frames = 0;
		}
	}

	class Hush : ILogHandler
	{
		public ILogHandler old;
		readonly Dictionary<(int, Type, string), int> seen = new();
		double since;
		int errs;

		public void LogFormat( LogType type, Object context, string format, params object[] args )
		{
			var text = format == "{0}" && args is { Length: 1 } && args[0] is string line ? line : format;
			if ( Pass( type, null, text ) )
				old.LogFormat( type, context, format, args );
		}

		public void LogException( Exception e, Object context )
		{
			if ( Pass( LogType.Exception, e.GetType(), e.Message ) )
				old.LogException( e, context );
		}

		bool Pass( LogType type, Type ex, string text )
		{
			var log = type == LogType.Log;
			if ( text is { Length: > 256 } )
				text = text.Substring( 0, 256 );
			lock ( seen )
			{
				if ( Nuh.Now - since >= 2 )
				{
					errs = 0;
					seen.Clear();
					since = Nuh.Now;
				}
				var key = ( (int)type, ex, text );
				if ( seen.TryGetValue( key, out var n ) )
				{
					seen[key] = n + 1;
					return n < 3;
				}
				if ( log ? seen.Count >= 1024 : errs >= 64 )
					return log;
				seen[key] = 1;
				errs += log ? 0 : 1;
				return true;
			}
		}
	}
}

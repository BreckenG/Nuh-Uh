using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;
using System.Reflection;

namespace NuhUh;

public enum Why { Crash, Lag, Spam }

public struct Record
{
	public bool Blocked;
	public Why Mood;
}

public static class Nuh
{
	class Dude
	{
		public readonly int[] Hits = new int[3];
		public double Heat;
		public double HeatAt;
		public double Cpu;
		public double CpuAt;
		public bool Done;
	}

	static readonly object Sync = new();
	static readonly Stopwatch Clock = Stopwatch.StartNew();
	static readonly Dictionary<int, Dude> Peers = new();
	static readonly Dictionary<(int, string), (double, double, double)> Buckets = new();
	static readonly Dictionary<string, Dictionary<int, double>> Seen = new();
	static readonly Dictionary<string, double> QuietUntil = new();
	static readonly Dictionary<string, double> LastLog = new();
	static readonly HashSet<string> Skids = new();
	static readonly HashSet<int> Warned = new();
	static readonly List<int> Gone = new();
	static readonly List<(int, string)> GoneBuckets = new();
	static double roomCpu;
	static double roomCpuAt;
	[ThreadStatic] internal static int Timed;
	public static volatile float Pressure;
	public static event Action NewRoom;

	public static double Now => Clock.Elapsed.TotalSeconds;
	public static int MyNumber => PhotonNetwork.LocalPlayer.ActorNumber;
	public static bool IsMe( int actor ) => actor <= 0 || actor == MyNumber;
	public static bool Master( int actor ) => PhotonNetwork.CurrentRoom?.MasterClientId == actor;
	public static bool Ok( int a, string n, float r, float b ) => Take( a, n, r, b, true );
	public static bool OkQuiet( int a, string n, float r, float b ) => Take( a, n, r, b, false );
	public static bool OkMove( int a, string n, float r, float b ) => Take( a, n, r, b, true, true );

	static Dude Get( int actor ) => Peers.TryGetValue( actor, out var d ) ? d : Peers[actor] = new Dude();
	static double Decay( double v, double at, double now ) => v * Math.Exp( ( at - now ) / 2.0 );

	static bool Take( int actor, string name, float rate, float burst, bool report, bool move = false )
	{
		if ( IsMe( actor ) )
			return true;
		lock ( Sync )
		{
			var done = Peers.TryGetValue( actor, out var d ) && d.Done;
			if ( done && !Master( actor ) && !move )
				return false;
			var now = Now;
			var (left, fair, last) = Buckets.TryGetValue( ( actor, name ), out var b ) ? b : ( burst, burst, now );
			var scale = Scale( actor, now );
			left = Math.Min( Math.Max( 1, burst * scale ), left + ( now - last ) * rate * scale );
			fair = Math.Min( burst, fair + ( now - last ) * rate );
			var over = fair < 1;
			Buckets[( actor, name )] = ( left >= 1 ? left - 1 : left, over ? fair : fair - 1, now );
			if ( left >= 1 )
				return true;
			report &= over;
		}
		if ( report )
			Bonk( actor, name, 1, Why.Spam );
		return false;
	}

	public static void Charge( int actor, double seconds )
	{
		if ( actor == Timed || seconds <= 0 || IsMe( actor ) )
			return;
		lock ( Sync )
		{
			var now = Now;
			var d = Get( actor );
			d.Cpu = Decay( d.Cpu, d.CpuAt, now ) + seconds;
			d.CpuAt = now;
			roomCpu = Decay( roomCpu, roomCpuAt, now ) + seconds;
			roomCpuAt = now;
		}
	}
	static double ShareOf( int actor, double now )
	{
		var all = Decay( roomCpu, roomCpuAt, now );
		var mine = Peers.TryGetValue( actor, out var d ) ? Decay( d.Cpu, d.CpuAt, now ) : 0;
		return all <= 1e-6 ? 0 : Math.Min( 1, mine / all );
	}

	static double Scale( int actor, double now )
	{
		var p = Pressure;
		if ( p <= 0.01f )
			return 1;
		var share = ShareOf( actor, now );
		return Math.Max( 0.02, 1.0 / ( 1.0 + p * ( 0.5 + 12.0 * share * share ) ) );
	}

	public static float Slice( int actor )
	{
		lock ( Sync )
			return (float)ShareOf( actor, Now );
	}

	public static double Spent( int actor )
	{
		lock ( Sync )
			return Peers.TryGetValue( actor, out var d ) ? Decay( d.Cpu, d.CpuAt, Now ) : 0;
	}

	public static int Fatty( out float share )
	{
		var top = -1;
		share = 0;
		lock ( Sync )
			foreach ( var kv in Peers )
			{
				var s = (float)ShareOf( kv.Key, Now );
				if ( kv.Value.Done || s <= share )
					continue;
				share = s;
				top = kv.Key;
			}
		return top;
	}

	public static void Nah( int actor, string reason, int weight )
	{
		if ( weight > 0 )
			Bonk( actor, reason, weight );
	}

	public static void Bonk( int actor, string reason, int weight, Why kind = Why.Crash )
	{
		if ( IsMe( actor ) )
			return;
		lock ( Sync )
		{
			var guy = Get( actor );
			if ( guy.Done || weight < 5 && kind != Why.Lag && EveryoneDidIt( reason, actor ) )
				return;
			guy.Heat = Math.Max( 0, guy.Heat - ( Now - guy.HeatAt ) ) + weight;
			guy.HeatAt = Now;
			guy.Hits[(int)kind] += weight;
			if ( guy.Heat < 29.5 )
				return;
		}
		Cook( actor, reason, kind );
	}


	public static void Cook( int actor, string reason, Why kind = Why.Crash )
	{
		if ( IsMe( actor ) )
			return;
		var uid = PhotonNetwork.CurrentRoom?.GetPlayer( actor )?.UserId;
		lock ( Sync )
		{
			var guy = Get( actor );
			if ( guy.Done )
				return;
			guy.Done = true;
			if ( guy.Hits[0] + guy.Hits[1] + guy.Hits[2] == 0 )
				guy.Hits[(int)kind] = 1;
			if ( !string.IsNullOrEmpty( uid ) )
				Skids.Add( uid );
		}
		Yap( "stop" + actor, $"blocked {actor} ({reason})" );
	}

	static bool EveryoneDidIt( string reason, int actor )
	{
		if ( !Seen.TryGetValue( reason, out var who ) )
			Seen[reason] = who = new Dictionary<int, double>();
		var now = Now;
		who[actor] = now;
		var recent = 0;
		foreach ( var t in who.Values )
			if ( now - t < 10 )
				recent++;
		var quiet = QuietUntil.TryGetValue( reason, out var until ) && now < until;
		if ( recent < Math.Max( 3, ( PhotonNetwork.CurrentRoom?.PlayerCount ?? 0 ) / 2 ) )
			return quiet;
		QuietUntil[reason] = now + 10;
		if ( quiet )
			return true;
		foreach ( var pair in who )
			if ( now - pair.Value < 10 && Peers.TryGetValue( pair.Key, out var guy ) )
				guy.Heat = 0;
		Yap( "shrug:" + reason, "ignoring " + reason + " for 10s, " + recent + " people did it" );
		return true;
	}

	public static bool GetRecord( int actor, out Record v )
	{
		v = default;
		lock ( Sync )
		{
			if ( IsMe( actor ) || !Peers.TryGetValue( actor, out var d ) )
				return false;
			var h = d.Hits;
			if ( h[0] + h[1] + h[2] == 0 )
				return false;
			v.Blocked = d.Done;
			v.Mood = h[1] >= h[0] && h[1] >= h[2] ? Why.Lag : h[0] >= h[2] ? Why.Crash : Why.Spam;
			return true;
		}
	}

	public static bool Cooked( int actor )
	{
		lock ( Sync )
			return !IsMe( actor ) && Peers.TryGetValue( actor, out var d ) && d.Done && !Master( actor );
	}

	static bool InRoom(Player[] others, int actor)
	{
		foreach (var p in others)
			if (p.ActorNumber == actor)
				return true;
		return false;
	}

	public static void Tidy(Player[] others)
	{
		lock (Sync)
		{
			Gone.Clear();
			GoneBuckets.Clear();
			foreach (var id in Peers.Keys)
				if (!InRoom(others, id))
					Gone.Add(id);
			foreach (var key in Buckets.Keys)
				if (!InRoom(others, key.Item1))
					GoneBuckets.Add(key);
			foreach (var id in Gone) {
				foreach ( var who in Seen.Values )
					who.Remove( id );
				Peers.Remove(id);
				Warned.Remove(id);
			}
			foreach (var key in GoneBuckets)
				Buckets.Remove(key);

			foreach (var p in others)
			{
				if (string.IsNullOrEmpty(p.UserId) || !Skids.Contains(p.UserId) || !Warned.Add(p.ActorNumber))
					continue;
				var d = Get(p.ActorNumber);
				d.Heat = Math.Max(d.Heat, 30 * 0.75);
				d.HeatAt = Now;
				Yap("warm" + p.ActorNumber, "actor " + p.ActorNumber + " was blocked before");
			}
		}
	}

	public static void Fresh()
	{
		lock (Sync) {
			Peers.Clear();
			Buckets.Clear();
			Seen.Clear();
			QuietUntil.Clear();
			Warned.Clear();
			roomCpu = 0;
		}
		lock ( LastLog )
			LastLog.Clear();
		var resets = NewRoom;
		if ( resets == null )
			return;
		foreach ( Action reset in resets.GetInvocationList() )
			try { reset(); }
			catch ( Exception e ) { Eat( e, "room " + reset.Method.Name ); }
	}

	public static void Yap( string key, string msg )
	{
		lock ( LastLog )
		{
			if ( LastLog.TryGetValue( key, out var last ) && Now - last < 2 )
				return;
			LastLog[key] = Now;
		}
		Plugin.Yap.LogWarning( msg );
	}
	public static Exception Eat( Exception e, string where )
	{
		if ( e != null )
			Yap( "ate:" + where, $"{where} threw {e.GetType().Name}: {e.Message}" );
		return null;
	}

	public static void Hook( MethodBase target, string tag, HarmonyMethod prefix = null, HarmonyMethod postfix = null,
		HarmonyMethod finalizer = null, HarmonyMethod transpiler = null )
	{
		try { Plugin.H.Patch( target, prefix, postfix, transpiler, finalizer, null ); }
		catch ( Exception ex ) { Yap( "hook:" + tag, "hook failed " + tag + ": " + ex.Message ); }
	}

	public static bool Finite( float f ) => float.IsFinite( f );
	public static bool Sane( float f, float limit ) => Math.Abs( f ) <= limit;
	public static bool Sane( Vector3 v, float limit ) => Sane( v.x, limit ) && Sane( v.y, limit ) && Sane( v.z, limit );
	public static bool Sane( Quaternion q ) => Sane( q.x, 2f ) && Sane( q.y, 2f ) && Sane( q.z, 2f ) && Sane( q.w, 2f );
}

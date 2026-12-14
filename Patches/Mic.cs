using System;
using System.Collections.Generic;
using HarmonyLib;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Voice;
using System.Diagnostics;

namespace NuhUh;

public static class Mic
{
	public static void Init() { }

	static int WhoIs( LoadBalancingTransport lbt, int sender )
	{
		var id = lbt.CurrentRoom?.GetPlayer( sender )?.UserId;
		var found = 0;
		if ( string.IsNullOrEmpty( id ) )
			return 0;
		foreach ( var p in NetworkSystem.Instance.netPlayerCache )
		{
			if ( p.MothershipId != id )
				continue;
			if ( found != 0 || p.IsLocal )
				return 0;
			found = p.ActorNumber;
		}
		return found;
	}

	static bool Bad( int actor )
	{
		Nuh.Nah( actor, "bad voice data", 3 );
		return false;
	}
	static bool Owns( object view, int actor ) => view is int v && v / PhotonNetwork.MAX_VIEW_IDS == actor;

	[HarmonyPatch( typeof( LoadBalancingTransport2 ), nameof( LoadBalancingTransport2.onVoiceFrameEvent ) )]
	static class FrameEvent
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( LoadBalancingTransport2 __instance, object content0, int playerId, int localPlayerId )
		{
			if ( playerId == localPlayerId )
				return true;
			var slice = content0 as ByteArraySlice;
			var ok = Check( __instance, slice, slice?.Buffer ?? content0 as byte[], playerId );
			if ( !ok )
				slice?.Release();
			return ok;
		}

		static bool Check( LoadBalancingTransport2 lbt, ByteArraySlice slice, byte[] buf, int sender )
		{
			var actor = WhoIs( lbt, sender );
			var at = slice?.Offset ?? 0;
			var len = slice?.Count ?? buf?.Length ?? 0;
			if ( actor == 0 || Nuh.Cooked( actor ) )
				return false;
			if ( buf == null || len < 3 || len > 500 || at < 0 || at > buf.Length - len )
				return Bad( actor );
			return buf[at] is 3 or 4 && buf[at] <= len || Bad( actor );
		}

		static Exception Finalizer( Exception __exception ) => Nuh.Eat( __exception, "voice" );
	}

	[HarmonyPatch( typeof( LoadBalancingTransport ), "onEventActionVoiceClient" )]
	static class Event
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( LoadBalancingTransport __instance, EventData ev )
		{
			if ( ev.Code != 202 || ev.Sender == __instance.LocalPlayer.ActorNumber )
				return true;
			var actor = WhoIs( __instance, ev.Sender );
			if ( actor == 0 || Nuh.Cooked( actor ) )
				return false;
			if ( ev[245] is not object[] { Length: 3 or 4 } msg || msg[0] is not byte id || msg[1] is not byte sub )
				return Bad( actor );
			if ( id != 0 )
				return msg[2] is byte[] { Length: <= 500 } && ( msg.Length == 3 || msg[3] is byte ) || Bad( actor );
			if ( !Nuh.Ok( actor, "voice chatter", 6, 16 ) )
				return false;
			if ( sub == 2 )
				return msg[2] is byte[] { Length: > 0 and <= 16 } || Bad( actor );
			if ( sub != 1 || msg[2] is not object[] { Length: >= 1 and <= 4 } infos )
				return Bad( actor );
			foreach ( var info in infos )
			{
				if ( !InfoOk( info, actor ) )
					return Bad( actor );
			}
			return true;
		}

		static bool InfoOk( object info, int actor )
		{
			if ( info is not Dictionary<byte, object> d || d.Count > 16 || !d.TryGetValue( 1, out var voice )
				|| voice is not byte || !d.TryGetValue( 11, out var num ) || num is not byte
				|| !d.TryGetValue( 10, out var view ) || !Owns( view, actor ) )
				return false;
			for ( byte k = 2; k <= 9; k++ )
			{
				if ( d.TryGetValue( k, out var val ) ? val is not int : k <= 5 )
					return false;
			}
			return d.TryGetValue( 12, out var codec ) && ( codec is int || codec is Codec );
		}
	}

	[HarmonyPatch( typeof( PhotonTransportProtocol ), nameof( PhotonTransportProtocol.onVoiceEvent ) )]
	static class Proto
	{
		static Exception Finalizer( Exception __exception ) => Nuh.Eat( __exception, "voice" );
	}

	[HarmonyPatch( typeof( VoiceClient ), nameof( VoiceClient.onVoiceInfo ) )]
	static class Hello
	{
		[HarmonyPriority(Priority.First)]
		static bool Prefix( VoiceClient __instance, int playerId, byte voiceId, VoiceInfo info,
			out (int Who, long When) __state )
		{
			__state = default;
			if (__instance.transport is not LoadBalancingTransport t || playerId == t.LocalPlayer.ActorNumber)
				return true;
			var actor = WhoIs(t, playerId);
			if (actor == 0 || !Nuh.Ok(actor, "voice hello", 2, 8))
				return false;
			if (voiceId == 0 || info.Codec != Codec.AudioOpus || info.Channels is not (1 or 2)
				|| info.SamplingRate is not (8000 or 12000 or 16000 or 24000 or 48000)
				|| info.FrameDurationUs is not (2500 or 5000 or 10000 or 20000 or 40000 or 60000)
				|| info.Bitrate is < 0 or > 30000 || !Owns(info.UserData, actor))
				return Bad(actor);

			var total = 0;
			var owned = 0;
			foreach (var pair in __instance.remoteVoices)
			{
				if (pair.Key == playerId && pair.Value.ContainsKey(voiceId))
					return false;
				if (pair.Key == t.LocalPlayer.ActorNumber)
					continue;
				total += pair.Value.Count;
				foreach (var v in pair.Value.Values)
				{
					if (Owns(v.Info.UserData, actor))
						owned++;
				}
			}
			if (owned >= 3)
				return Bad(actor);
			if (total >= 48 || !Nuh.Ok(actor, "new voice", 0.5f, 5) || !Nuh.Ok(actor, "voice remake", 1 / 60f, 10))
				return false;
			__state = (actor, Stopwatch.GetTimestamp());
			return true;
		}

		static Exception Finalizer( Exception __exception, (int Who, long When) __state )
		{
			if (__state.Who > 0)
			{
				var took = Stopwatch.GetTimestamp() - __state.When;
				Nuh.Charge(__state.Who, took / (double)Stopwatch.Frequency);
			}
			return Nuh.Eat(__exception, "voice");
		}
	}

	[HarmonyPatch( typeof( VoiceClient ), "onPlayerJoin" )]
	static class Join
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( VoiceClient __instance, int playerId )
		{
			if ( __instance.transport is not LoadBalancingTransport t || playerId == t.LocalPlayer.ActorNumber )
				return true;
			var actor = WhoIs( t, playerId );
			return actor == 0 || !Nuh.Cooked( actor ) && Nuh.Ok( actor, "voice knock", 1 / 15f, 6 );
		}
	}


	[HarmonyPatch( typeof( VoiceClient ), nameof( VoiceClient.onFrame ) )]
	static class Frame
	{
		[HarmonyPriority( Priority.First )]
		static bool Prefix( VoiceClient __instance, int playerId, byte voiceId, ref FrameBuffer receivedBytes,
			bool isLocalPlayer )
		{
			if ( isLocalPlayer || __instance.transport is not LoadBalancingTransport t )
				return true;
			var actor = WhoIs( t, playerId );
			var n = receivedBytes.Length;
			var flags = receivedBytes.Flags;
			if ( actor == 0 || Nuh.Cooked( actor ) )
				return false;
			if ( voiceId == 0 || n > 500 || ( flags == 0 ? n <= 0 : flags != FrameFlags.EndOfStream || n != 0 ) )
				return Bad( actor );
			if ( !__instance.remoteVoices.TryGetValue( playerId, out var all )
				|| !all.TryGetValue( voiceId, out var v ) )
			{
				Nuh.Ok( actor, "lost voice", 150, 300 );
				return false;
			}
			var rate = Math.Max( 120f, 1500000f / Math.Max( 2500, v.Info.FrameDurationUs ) );
			if ( !Owns( v.Info.UserData, actor ) || !Nuh.Ok( actor, "voice spam", rate * 4, rate * 8 )
				|| !Nuh.OkQuiet( actor, "voice bits", rate, rate * 2 ) )
				return false;
			lock ( v.frameQueue )
				return v.frameQueue.Count < Math.Max( 128, v.DelayFrames + 32 );
		}
	}

	[HarmonyPatch( typeof( RemoteVoice ), nameof( RemoteVoice.receiveBytes ) )]
	static class Skip
	{
		static void Prefix( RemoteVoice __instance, byte evNumber, out bool __state )
		{
			__state = false;
			System.Threading.Monitor.Enter( __instance, ref __state );
			var gap = ( evNumber - __instance.lastEvNumber - 1 ) & 255;
			if ( gap > 6 && gap < 127 )
				__instance.lastEvNumber = unchecked( (byte)( evNumber - 1 ) );
		}

		static void Finalizer( RemoteVoice __instance, bool __state )
		{
			if ( __state )
				System.Threading.Monitor.Exit( __instance );
		}
	}

	[HarmonyPatch( typeof( RemoteVoice ), nameof( RemoteVoice.removeAndDispose ) )]
	static class Bye
	{
		static Exception Finalizer( RemoteVoice __instance, Exception __exception )
		{
			if ( __exception == null )
				return null;
			try
			{
				__instance.Dispose();
			}
			catch { }
			return Nuh.Eat( __exception, "voice" );
		}
	}

	[HarmonyPatch( typeof( RemoteVoice ), "decodeThread" )]
	static class Decode
	{
		static Exception Finalizer( Exception __exception )
		{
			return Nuh.Eat( __exception, "voice" );
		}
	}
}

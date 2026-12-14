using System;
using BepInEx;
using HarmonyLib;
using Photon.Pun;
using BepInEx.Logging;

namespace NuhUh;

[BepInPlugin( "com.ophanim.nuhuh", "Nuh Uh", "1.0.0" )]
public class Plugin : BaseUnityPlugin
{
	public static ManualLogSource Yap;
	public static Harmony H;
	object lastRoom;
	double nextClean;

	void Awake()
	{
		Yap = Logger;
		H = new Harmony( "com.ophanim.nuhuh" );
		foreach ( var t in AccessTools.GetTypesFromAssembly( typeof( Plugin ).Assembly ) )
			try { H.CreateClassProcessor( t ).Patch(); }
			catch ( Exception ex ) { Yap.LogWarning( "patch failed " + t.Name + ": " + ex.Message ); }
		foreach (var init in new Action[] { RefDoSmth.Init, Laggy.Init, Packets.Init, Rpcs.Init, Rigs.Init, Stuff.Init,
			Mic.Init })
			try { init(); }
			catch (Exception ex) { Yap.LogWarning( $"{init.Method.DeclaringType.Name} init failed: {ex}" ); }
	}

	void Update()
	{
		object room = PhotonNetwork.InRoom ? PhotonNetwork.CurrentRoom : null;
		if ( room != lastRoom )
		{
			lastRoom = room;
			Nuh.Fresh();
		}
		if ( room == null || Nuh.Now < nextClean )
			return;
		nextClean = Nuh.Now + 1;
		Nuh.Tidy( PhotonNetwork.PlayerListOthers );
	}
}

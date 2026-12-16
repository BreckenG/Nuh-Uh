using System.Collections.Generic;
using HarmonyLib;
using GorillaTagScripts;
using GorillaTagScripts.Builder;
using UnityEngine;
using UnityEngine.Rendering;

namespace NuhUh;

static class Blocks
{
	const int MaxParticles = 12;
	static readonly Collider[] hits = new Collider[1024];
	static readonly HashSet<BuilderPiece> near = new();
	static readonly Dictionary<BuilderPiece, Saved> quiet = new();
	static readonly List<BuilderPiece> gone = new();
	static readonly Stack<Saved> pool = new();

	sealed class Saved
	{
		public readonly List<(MeshRenderer mesh, ShadowCastingMode mode)> shadows = new();
		public readonly List<(ParticleSystem ps, int max)> particles = new();
	}

	static double nextScan, holdUntil;
	static int slow;

	public static void Tick()
	{
		var now = Nuh.Now;
		slow = Time.unscaledDeltaTime > 0.033f ? System.Math.Min( 3, slow + 1 ) : 0;
		if ( now < nextScan || ( slow < 3 && quiet.Count == 0 ) )
			return;
		nextScan = now + 0.4;
		var cam = Camera.main;
		if ( !cam || BuilderTable.placedLayer is < 0 or > 31 )
		{
			Reset();
			return;
		}

		near.Clear();
		var count = Physics.OverlapSphereNonAlloc( cam.transform.position, 2f, hits,
			1 << BuilderTable.placedLayer, QueryTriggerInteraction.Ignore );
		for ( var i = 0; i < count; i++ )
		{
			var hit = hits[i];
			hits[i] = null;
			if ( hit && hit.TryGetComponent<BuilderPieceCollider>( out var link ) && link.piece &&
				link.piece.state == BuilderPiece.State.AttachedAndPlaced )
				near.Add( link.piece );
		}
		if ( near.Count >= 24 && slow >= 3 )
			holdUntil = now + 5;
		if ( near.Count < 16 )
			holdUntil = 0;
		if ( now >= holdUntil )
			near.Clear();

		foreach ( var piece in quiet.Keys )
			if ( !piece || !near.Contains( piece ) )
				gone.Add( piece );
		foreach ( var piece in gone )
			Restore( piece );
		gone.Clear();
		foreach ( var piece in near )
			if ( !quiet.ContainsKey( piece ) )
				Quiet( piece );
		near.Clear();
	}

	static void Quiet( BuilderPiece piece )
	{
		var saved = quiet[piece] = pool.Count > 0 ? pool.Pop() : new Saved();
		if ( piece.renderingDirect != null )
			foreach ( var mesh in piece.renderingDirect )
			{
				if ( !mesh )
					continue;
				var mode = mesh.shadowCastingMode;
				if ( mode is not ( ShadowCastingMode.On or ShadowCastingMode.TwoSided ) )
					continue;
				saved.shadows.Add( ( mesh, mode ) );
				mesh.shadowCastingMode = ShadowCastingMode.Off;
			}
		if ( piece.pieceComponents == null )
			return;
		foreach ( var component in piece.pieceComponents )
		{
			if ( component is not BuilderPieceParticleEmitter emitter || !emitter || emitter.particles == null )
				continue;
			foreach ( var ps in emitter.particles )
			{
				if ( !ps )
					continue;
				var main = ps.main;
				if ( main.maxParticles <= MaxParticles )
					continue;
				saved.particles.Add( ( ps, main.maxParticles ) );
				main.maxParticles = MaxParticles;
			}
		}
	}

	[HarmonyPatch( typeof( BuilderPiece ) )]
	static class PutBack
	{
		[HarmonyPrefix, HarmonyPatch( nameof( BuilderPiece.OnReturnToPool ) )]
		static void Pool( BuilderPiece __instance ) => Restore( __instance );

		[HarmonyPrefix, HarmonyPatch( nameof( BuilderPiece.SetState ) )]
		static void State( BuilderPiece __instance, BuilderPiece.State __0 )
		{
			if ( __0 != BuilderPiece.State.AttachedAndPlaced )
				Restore( __instance );
		}

		[HarmonyPrefix, HarmonyPatch( nameof( BuilderPiece.FindActiveRenderers ) )]
		static void Refresh( BuilderPiece __instance ) => Restore( __instance );
	}

	static void Restore( BuilderPiece piece )
	{
		if ( quiet.Remove( piece, out var saved ) )
			PutBackEffects( saved );
	}

	static void PutBackEffects( Saved saved )
	{
		foreach ( var ( mesh, mode ) in saved.shadows )
			if ( mesh && mesh.shadowCastingMode == ShadowCastingMode.Off )
				mesh.shadowCastingMode = mode;
		foreach ( var ( ps, max ) in saved.particles )
			if ( ps && ps.main.maxParticles == MaxParticles )
			{
				var main = ps.main;
				main.maxParticles = max;
			}
		saved.shadows.Clear();
		saved.particles.Clear();
		pool.Push( saved );
	}

	public static void Reset()
	{
		foreach ( var saved in quiet.Values )
			PutBackEffects( saved );
		pool.Clear();
		quiet.Clear();
		near.Clear();
		gone.Clear();
		nextScan = holdUntil = slow = 0;
	}
}

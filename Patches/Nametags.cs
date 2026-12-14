using UnityEngine;
using HarmonyLib;

namespace NuhUh;

[HarmonyPatch( typeof( VRRig ), "SerializeReadShared" )]
static class Nametags
{
	static Sprite pic;

	static void Postfix( VRRig __instance )
	{
		var tag = __instance.playerText1;
		var badge = tag.transform.Find( "nuhuh" );
		var blocked = Nuh.GetRecord( __instance.creator?.ActorNumber ?? -1, out var rec ) && rec.Blocked;
		if ( !blocked )
		{
			if ( badge )
				badge.gameObject.SetActive( false );
			return;
		}

		if ( rec.Mood == Why.Lag )
			tag.color = new Color32( 224, 160, 48, 255 );
		else if ( rec.Mood == Why.Spam )
			tag.color = new Color32( 155, 132, 212, 255 );
		else
			tag.color = new Color32( 217, 83, 79, 255 );

		if ( !badge )
		{
			if (!pic)
			{
				var tex = new Texture2D(2, 2);
				using var s = typeof(Nametags).Assembly.GetManifestResourceStream("ophanim.png");
				var buf = new byte[s.Length];
				s.Read(buf, 0, buf.Length);
				tex.LoadImage(buf);
				pic = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), Vector2.one * 0.5f, tex.width);
			}
			badge = new GameObject( "nuhuh" ) { layer = tag.gameObject.layer }.transform;
			badge.SetParent( tag.transform, false );
			badge.gameObject.AddComponent<SpriteRenderer>().sprite = pic;
		}
		var b = tag.textBounds;
		badge.localPosition = new Vector3( b.max.x + b.size.y * 0.7f, b.center.y, 0 );
		badge.localScale = Vector3.one * b.size.y * 1.3f;
		badge.gameObject.SetActive( true );
	}
}

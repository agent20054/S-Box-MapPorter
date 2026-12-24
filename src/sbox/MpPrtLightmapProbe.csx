using System;
using System.Text;

/// <summary>Written by MapPorter. When the map is opened in the editor, this writes where s&box placed every lightmapped
/// mesh's corners in the lightmap, so MapPorter can lay GMod's lighting out exactly there on the next bake.
/// It only reads the scene and writes one text file to s&box's data folder.</summary>
public sealed class MpPrtLightmapProbe : Component, Component.ExecuteInEditor
{
	[Property] public string MapName { get; set; } = "map";

	int frames;
	bool done;

	protected override void OnEnabled()
	{
		frames = 0;
		done = false;
	}

	protected override void OnUpdate()
	{
		// a running game may have hidden some of the meshes already
		if ( done || !Scene.IsEditor ) return;
		frames++;
		if ( frames < 30 ) return;
		var sb = new StringBuilder();
		var meshes = 0;
		foreach ( var mc in Scene.GetAllComponents<MeshComponent>() )
		{
			if ( !mc.LightmapOffset.HasValue ) continue;
			if ( mc.Model == null ) { if ( frames < 600 ) return; continue; }
			var verts = mc.Model.GetVertices();
			if ( verts == null ) continue;
			meshes++;
			var off = mc.LightmapOffset.Value;
			sb.Append( "M " + ((int)off.x) + "," + ((int)off.y) + " " + mc.GameObject.Name + " " + verts.Length + "\n" );
			for ( var i = 0; i < verts.Length; i++ )
			{
				var v = verts[i];
				sb.Append( v.Position.x.ToString( "R" ) + "," + v.Position.y.ToString( "R" ) + "," + v.Position.z.ToString( "R" ) + " "
					+ v.TexCoord1.x.ToString( "R" ) + "," + v.TexCoord1.y.ToString( "R" ) + "\n" );
			}
		}
		done = true;
		try
		{
			FileSystem.Data.WriteAllText( "mapporter_lm_" + MapName + ".txt", sb.ToString() );
			Log.Info( "MapPorter: saved the lightmap layout of " + meshes + " meshes for " + MapName + ". Bake the map again to use it." );
		}
		catch ( Exception ex ) { Log.Warning( "MapPorter: could not save the lightmap layout: " + ex.Message ); }
	}
}

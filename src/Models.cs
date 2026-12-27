using System.Globalization;
using System.Numerics;
using System.Text;

namespace MapPorter;

/// <summary>Turns Source .mdl/.vvd/.vtx models into an .smd mesh plus an s&box .vmdl that imports it.</summary>
sealed class ModelConverter( ScanResult content, string assetsRoot, MaterialConverter mats, Action<string> log )
{
	readonly Dictionary<string, string?> done = new( StringComparer.Ordinal );
	public readonly List<string> Problems = [];
	public int ModelsWritten;
	static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

	/// <summary>The .vmdl path for a model, converting it on first use; null when it can't be converted.</summary>
	public int Dropped;

	/// <summary>A copy of a model without the triangles <paramref name="drop"/> picks (tested at each triangle's middle, in
	/// the model's own space). Used for 3D skybox models, whose parts that reach into the playable map GMod never shows.
	/// Null when nothing is dropped (use the normal model) or the model can't be read.</summary>
	public string? GetClipped( string mdlPath, string tag, Func<Vector3, bool> drop, int skin = 0 )
	{
		mdlPath = Paths.Norm( mdlPath );
		var basePath = mdlPath.EndsWith( ".mdl" ) ? mdlPath[..^4] : mdlPath;
		var mdl = content.Read( basePath + ".mdl" );
		var vvd = content.Read( basePath + ".vvd" );
		var vtx = content.Read( basePath + ".dx90.vtx" ) ?? content.Read( basePath + ".vtx" ) ?? content.Read( basePath + ".dx80.vtx" ) ?? content.Read( basePath + ".sw.vtx" );
		if ( mdl is null || vvd is null || vtx is null ) return null;
		var before = Dropped;
		var built = BuildObj( mdl, vvd, vtx, skin, -1, drop );
		if ( Dropped == before ) return null;
		if ( built is null ) return "";
		var rel = $"{basePath}_sky{tag}";
		var objOut = Path.Combine( assetsRoot, rel + ".obj" );
		Directory.CreateDirectory( Path.GetDirectoryName( objOut )! );
		if ( !File.Exists( objOut ) || File.ReadAllText( objOut ) != built.Value.Obj ) File.WriteAllText( objOut, built.Value.Obj );
		WriteVmdl( Path.Combine( assetsRoot, rel + ".vmdl" ), rel + ".obj", built.Value.Materials, false, SurfaceProp( mdl ), false );
		return rel + ".vmdl";
	}

	public string? Get( string mdlPath, bool physicsHull, int skin = 0 )
	{
		mdlPath = Paths.Norm( mdlPath );
		var key = $"{mdlPath}|{(physicsHull ? 1 : 0)}|{skin}";
		if ( done.TryGetValue( key, out var v ) ) return v;
		try { v = Convert( mdlPath, physicsHull, skin ); }
		catch ( Exception e ) { Problems.Add( $"model failed: {mdlPath} ({e.Message})" ); v = null; }
		done[key] = v;
		return v;
	}

	readonly Dictionary<string, AnimatedModel?> animDone = [];

	/// <summary>A model split into one rigid part per bone plus its animations (only the named sequences, and the idle),
	/// so a prop_dynamic can play SetAnimation by moving the parts. Null when the model has nothing to animate.</summary>
	public AnimatedModel? GetAnimated( string mdlPath, int skin, ISet<string> wanted )
	{
		mdlPath = Paths.Norm( mdlPath );
		var key = $"{mdlPath}|{skin}";
		if ( animDone.TryGetValue( key, out var v ) ) return v;
		try { v = ConvertAnimated( mdlPath, skin, wanted ); }
		catch ( Exception e ) { Problems.Add( $"animated model failed: {mdlPath} ({e.Message})" ); v = null; }
		return animDone[key] = v;
	}

	AnimatedModel? ConvertAnimated( string mdlPath, int skin, ISet<string> wanted )
	{
		var basePath = mdlPath.EndsWith( ".mdl" ) ? mdlPath[..^4] : mdlPath;
		var mdl = content.Read( basePath + ".mdl" );
		var vvd = content.Read( basePath + ".vvd" );
		var vtx = content.Read( basePath + ".dx90.vtx" ) ?? content.Read( basePath + ".vtx" ) ?? content.Read( basePath + ".dx80.vtx" ) ?? content.Read( basePath + ".sw.vtx" );
		if ( mdl is null || vvd is null || vtx is null ) return null;
		var skel = BonePose.Skeleton( mdl );
		if ( skel is null ) return null;
		var seqs = BonePose.Sequences( mdl, skel, wanted );
		// nothing moves: the plain model does
		if ( seqs.Count == 0 || !seqs.Any( q => q.Moves ) ) return null;
		var used = ReadVvd( vvd ).Select( x => x.Bone ).Distinct().OrderBy( b => b ).ToList();
		var parts = new List<(int Bone, string Vmdl)>();
		var sides = new Dictionary<int, List<(Vector3 Facing, string Vmdl)>>();
		var surface = SurfaceProp( mdl );
		foreach ( var bone in used )
		{
			var suffix = $"_b{bone}" + (skin > 0 ? $"_skin{skin}" : "");
			var objRel = basePath + suffix + ".obj";
			var vmdlRel = basePath + suffix + ".vmdl";
			var vmdlOut = Path.Combine( assetsRoot, vmdlRel );
			{
				var built = BuildObj( mdl, vvd, vtx, skin, bone );
				if ( built is null ) continue;
				var objOut = Path.Combine( assetsRoot, objRel );
				// rewritten only when it changed, so s&box doesn't recompile the part every bake
				if ( !File.Exists( objOut ) || File.ReadAllText( objOut ) != built.Value.Obj || !File.Exists( vmdlOut ) )
				{
					Directory.CreateDirectory( Path.GetDirectoryName( objOut )! );
					File.WriteAllText( objOut, built.Value.Obj );
					WriteVmdl( vmdlOut, objRel, built.Value.Materials, false, surface );
					ModelsWritten++;
				}
			}
			RefreshMaterials( vmdlOut );
			parts.Add( (bone, vmdlRel) );
			if ( ModelMaterials( vmdlRel ).Any( m => mats.UsesEnvCubemap( m.Source ) ) ) sides[bone] = Sides( Path.Combine( assetsRoot, objRel ), basePath + suffix, surface );
		}
		return parts.Count == 0 ? null : new AnimatedModel( parts, skel.Parent, skel.Pos, skel.Rot, seqs ) { Sides = sides };
	}

	/// <summary>A shiny part cut into up to six models by the way its triangles face, so the two sides of a door can
	/// reflect what is on their own side.</summary>
	List<(Vector3 Facing, string Vmdl)> Sides( string objPath, string baseRel, string surface )
	{
		Vector3[] axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
		string[] names = ["px", "nx", "py", "ny", "pz", "nz"];
		var lines = File.ReadAllLines( objPath );
		var materials = ModelMaterials( baseRel + ".vmdl" ).Select( m => m.Vmat ).ToList();
		var normals = new List<Vector3>();
		var shared = new StringBuilder();
		var faces = axes.Select( _ => new StringBuilder() ).ToArray();
		var last = new string?[6];
		var use = "";
		foreach ( var line in lines )
		{
			if ( line.StartsWith( "usemtl " ) ) { use = line; continue; }
			if ( !line.StartsWith( "f " ) )
			{
				shared.Append( line ).Append( '\n' );
				// the .obj is y up: its y z x are the model's
				if ( line.StartsWith( "vn " ) ) { var t = line.Split( ' ' ); normals.Add( new Vector3( float.Parse( t[3], Inv ), float.Parse( t[1], Inv ), float.Parse( t[2], Inv ) ) ); }
				continue;
			}
			var n = Vector3.Zero;
			foreach ( var c in line.Split( ' ' ).Skip( 1 ) ) n += normals[int.Parse( c[(c.LastIndexOf( '/' ) + 1)..], Inv ) - 1];
			var side = Enumerable.Range( 0, 6 ).MaxBy( i => Vector3.Dot( axes[i], n ) );
			if ( last[side] != use ) faces[side].Append( last[side] = use ).Append( '\n' );
			faces[side].Append( line ).Append( '\n' );
		}
		var r = new List<(Vector3, string)>();
		for ( var i = 0; i < 6; i++ )
		{
			if ( faces[i].Length == 0 ) continue;
			var rel = $"{baseRel}_{names[i]}";
			var obj = shared.ToString() + faces[i];
			var objOut = Path.Combine( assetsRoot, rel + ".obj" ); var vmdlOut = Path.Combine( assetsRoot, rel + ".vmdl" );
			if ( !File.Exists( objOut ) || File.ReadAllText( objOut ) != obj || !File.Exists( vmdlOut ) )
			{
				File.WriteAllText( objOut, obj );
				WriteVmdl( vmdlOut, rel + ".obj", materials, false, surface, false );
				ModelsWritten++;
			}
			r.Add( (axes[i], rel + ".vmdl") );
		}
		return r;
	}

	/// <summary>The source materials a converted model uses (its default material group), by their .vmat in the model.</summary>
	public List<(string Vmat, string Source)> ModelMaterials( string vmdlRel )
	{
		var path = Path.Combine( assetsRoot, vmdlRel );
		var list = new List<(string, string)>();
		if ( !File.Exists( path ) ) return list;
		var text = File.ReadAllText( path );
		var end = text.IndexOf( "_class = \"MaterialGroup\"", StringComparison.Ordinal );
		if ( end >= 0 ) text = text[..end];
		foreach ( System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches( text, "to = \"materials/(.+?)\\.vmat\"" ) )
			list.Add( ($"materials/{m.Groups[1].Value}.vmat", m.Groups[1].Value) );
		return list;
	}

	/// <summary>Rewrites a model's extra material groups (the per-cubemap copies MapPorter adds), keeping its default group.</summary>
	public void SetMaterialGroups( string vmdlRel, IEnumerable<(string Name, List<(string From, string To)> Remaps)> groups )
	{
		var path = Path.Combine( assetsRoot, vmdlRel );
		if ( !File.Exists( path ) ) return;
		var text = File.ReadAllText( path );
		// drop groups an earlier bake added
		text = System.Text.RegularExpressions.Regex.Replace( text, @"\t+\{\s*_class = ""MaterialGroup""\s*name = ""cm_[^""]*"".*?\]\s*\},\r?\n", "", System.Text.RegularExpressions.RegexOptions.Singleline );
		const string anchor = "global_default_material = \"\"";
		var at = text.IndexOf( anchor, StringComparison.Ordinal );
		if ( at < 0 ) return;
		at = text.IndexOf( "},", at, StringComparison.Ordinal );
		if ( at < 0 ) return;
		at = text.IndexOf( '\n', at ) + 1;
		var sb = new StringBuilder();
		foreach ( var (name, remaps) in groups )
		{
			sb.AppendLine( "\t\t\t\t\t{" );
			sb.AppendLine( "\t\t\t\t\t\t_class = \"MaterialGroup\"" );
			sb.AppendLine( $"\t\t\t\t\t\tname = \"{name}\"" );
			sb.AppendLine( "\t\t\t\t\t\tremaps = " );
			sb.AppendLine( "\t\t\t\t\t\t[" );
			foreach ( var (from, to) in remaps )
			{
				sb.AppendLine( "\t\t\t\t\t\t\t{" );
				sb.AppendLine( $"\t\t\t\t\t\t\t\tfrom = \"{from}\"" );
				sb.AppendLine( $"\t\t\t\t\t\t\t\tto = \"{to}\"" );
				sb.AppendLine( "\t\t\t\t\t\t\t}," );
			}
			sb.AppendLine( "\t\t\t\t\t\t]" );
			sb.AppendLine( "\t\t\t\t\t}," );
		}
		text = text[..at] + sb + text[at..];
		if ( text != File.ReadAllText( path ) ) File.WriteAllText( path, text );
	}

	/// <summary>A model kept from an earlier bake still gets its materials converted again, so material fixes reach it.</summary>
	void RefreshMaterials( string vmdlOut )
	{
		if ( !File.Exists( vmdlOut ) ) return;
		var text = File.ReadAllText( vmdlOut );
		var end = text.IndexOf( "_class = \"MaterialGroup\"", StringComparison.Ordinal );
		if ( end >= 0 ) text = text[..end];
		foreach ( System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches( text, "to = \"materials/(.+?)\\.vmat\"" ) )
			if ( !m.Groups[1].Value.StartsWith( "dev/" ) && !m.Groups[1].Value.StartsWith( "tools/" ) && !m.Groups[1].Value.StartsWith( "default/" ) ) mats.Get( m.Groups[1].Value );
	}

	string? Convert( string mdlPath, bool physicsHull, int skin )
	{
		var basePath = mdlPath.EndsWith( ".mdl" ) ? mdlPath[..^4] : mdlPath;
		var suffix = (physicsHull ? "_phys" : "") + (skin > 0 ? $"_skin{skin}" : "");
		var vmdlRel = basePath + suffix + ".vmdl";
		var smdRel = basePath + (skin > 0 ? $"_skin{skin}" : "") + ".obj";
		var vmdlOut = Path.Combine( assetsRoot, vmdlRel );
		if ( File.Exists( vmdlOut ) ) { RefreshMaterials( vmdlOut ); return vmdlRel; }

		var mdl = content.Read( basePath + ".mdl" );
		var vvd = content.Read( basePath + ".vvd" );
		var vtx = content.Read( basePath + ".dx90.vtx" ) ?? content.Read( basePath + ".vtx" ) ?? content.Read( basePath + ".dx80.vtx" ) ?? content.Read( basePath + ".sw.vtx" );
		if ( mdl is null || vvd is null || vtx is null )
		{
			Problems.Add( $"model not found: {mdlPath}" + (mdl is null ? "" : vvd is null ? " (no .vvd)" : " (no .vtx)") );
			return null;
		}

		var smdOut = Path.Combine( assetsRoot, smdRel );
		var built = BuildObj( mdl, vvd, vtx, skin );
		if ( built is null ) { Problems.Add( $"model has no geometry: {mdlPath}" ); return null; }
		var (obj, materials) = built.Value;
		Directory.CreateDirectory( Path.GetDirectoryName( smdOut )! );
		File.WriteAllText( smdOut, obj );

		WriteVmdl( vmdlOut, smdRel, materials, physicsHull, SurfaceProp( mdl ) );
		ModelsWritten++;
		return vmdlRel;
	}

	static string CStr( byte[] d, int at )
	{
		if ( at < 0 || at >= d.Length ) return "";
		var end = Array.IndexOf( d, (byte)0, at );
		return Encoding.UTF8.GetString( d, at, (end < 0 ? d.Length : end) - at );
	}

	static string SurfaceProp( byte[] mdl )
	{
		// studiohdr_t.surfacepropindex is at offset 308
		if ( mdl.Length < 312 ) return "default";
		var idx = BitConverter.ToInt32( mdl, 308 );
		var s = CStr( mdl, idx );
		return s.Length is > 0 and < 64 && s.All( c => char.IsLetterOrDigit( c ) || c == '_' ) ? s.ToLowerInvariant() : "default";
	}

	/// <summary>Vertex positions, normals and UVs of LOD 0, with the .vvd fixup table applied.</summary>

	internal static void WriteVmdl( string vmdlOut, string smdRel, List<string> materials, bool physicsHull, string surface, bool collision = true )
	{
		var sb = new StringBuilder();
		sb.AppendLine( "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc29:version{3cec427c-1b0e-4d48-a90a-0436f33a6041} -->" );
		sb.AppendLine( "{" );
		sb.AppendLine( "\trootNode = " );
		sb.AppendLine( "\t{" );
		sb.AppendLine( "\t\t_class = \"RootNode\"" );
		sb.AppendLine( "\t\tchildren = " );
		sb.AppendLine( "\t\t[" );
		sb.AppendLine( "\t\t\t{" );
		sb.AppendLine( "\t\t\t\t_class = \"RenderMeshList\"" );
		sb.AppendLine( "\t\t\t\tchildren = " );
		sb.AppendLine( "\t\t\t\t[" );
		sb.AppendLine( "\t\t\t\t\t{" );
		sb.AppendLine( "\t\t\t\t\t\t_class = \"RenderMeshFile\"" );
		sb.AppendLine( "\t\t\t\t\t\tname = \"LOD0\"" );
		sb.AppendLine( $"\t\t\t\t\t\tfilename = \"{smdRel}\"" );
		sb.AppendLine( "\t\t\t\t\t\timport_translation = [ 0.0, 0.0, 0.0 ]" );
		sb.AppendLine( "\t\t\t\t\t\timport_rotation = [ 0.0, 0.0, 0.0 ]" );
		sb.AppendLine( "\t\t\t\t\t\timport_scale = 1.0" );
		sb.AppendLine( "\t\t\t\t\t}," );
		sb.AppendLine( "\t\t\t\t]" );
		sb.AppendLine( "\t\t\t}," );
		if ( collision ) {
		sb.AppendLine( "\t\t\t{" );
		sb.AppendLine( "\t\t\t\t_class = \"PhysicsShapeList\"" );
		sb.AppendLine( "\t\t\t\tchildren = " );
		sb.AppendLine( "\t\t\t\t[" );
		sb.AppendLine( "\t\t\t\t\t{" );
		sb.AppendLine( $"\t\t\t\t\t\t_class = \"{(physicsHull ? "PhysicsHullFile" : "PhysicsMeshFile")}\"" );
		sb.AppendLine( "\t\t\t\t\t\tname = \"collision\"" );
		sb.AppendLine( "\t\t\t\t\t\tparent_bone = \"\"" );
		sb.AppendLine( $"\t\t\t\t\t\tsurface_prop = \"{surface}\"" );
		sb.AppendLine( "\t\t\t\t\t\tcollision_tags = \"solid\"" );
		sb.AppendLine( $"\t\t\t\t\t\tfilename = \"{smdRel}\"" );
		sb.AppendLine( "\t\t\t\t\t\timport_scale = 1.0" );
		if ( physicsHull ) sb.AppendLine( "\t\t\t\t\t\tmaxHullVertices = 64" );
		sb.AppendLine( "\t\t\t\t\t}," );
		sb.AppendLine( "\t\t\t\t]" );
		sb.AppendLine( "\t\t\t}," );
		}
		sb.AppendLine( "\t\t\t{" );
		sb.AppendLine( "\t\t\t\t_class = \"MaterialGroupList\"" );
		sb.AppendLine( "\t\t\t\tchildren = " );
		sb.AppendLine( "\t\t\t\t[" );
		sb.AppendLine( "\t\t\t\t\t{" );
		sb.AppendLine( "\t\t\t\t\t\t_class = \"DefaultMaterialGroup\"" );
		sb.AppendLine( "\t\t\t\t\t\tremaps = " );
		sb.AppendLine( "\t\t\t\t\t\t[" );
		for ( var i = 0; i < materials.Count; i++ )
		{
			sb.AppendLine( "\t\t\t\t\t\t\t{" );
			sb.AppendLine( $"\t\t\t\t\t\t\t\tfrom = \"mat{i}.vmat\"" );
			sb.AppendLine( $"\t\t\t\t\t\t\t\tto = \"{materials[i]}\"" );
			sb.AppendLine( "\t\t\t\t\t\t\t}," );
		}
		sb.AppendLine( "\t\t\t\t\t\t]" );
		sb.AppendLine( "\t\t\t\t\t\tuse_global_default = false" );
		sb.AppendLine( "\t\t\t\t\t\tglobal_default_material = \"\"" );
		sb.AppendLine( "\t\t\t\t\t}," );
		sb.AppendLine( "\t\t\t\t]" );
		sb.AppendLine( "\t\t\t}," );
		sb.AppendLine( "\t\t]" );
		sb.AppendLine( "\t\tmodel_archetype = \"\"" );
		sb.AppendLine( "\t\tprimary_associated_entity = \"\"" );
		sb.AppendLine( "\t\tanim_graph_name = \"\"" );
		sb.AppendLine( "\t}" );
		sb.AppendLine( "}" );
		Directory.CreateDirectory( Path.GetDirectoryName( vmdlOut )! );
		File.WriteAllText( vmdlOut, sb.ToString() );
	}

	/// <summary>The tangents of the vertices <see cref="ReadVvd"/> gives, in the same order.</summary>
	public static Vector4[] ReadTangents( byte[] vvd )
	{
		int numLod0 = BitConverter.ToInt32( vvd, 16 ), numFixups = BitConverter.ToInt32( vvd, 48 ), fixupStart = BitConverter.ToInt32( vvd, 52 ), start = BitConverter.ToInt32( vvd, 60 );
		float F( int at ) => at + 4 <= vvd.Length ? BitConverter.ToSingle( vvd, at ) : 0;
		Vector4 One( int i ) => new( F( start + i * 16 ), F( start + i * 16 + 4 ), F( start + i * 16 + 8 ), F( start + i * 16 + 12 ) );
		if ( numFixups == 0 ) return Enumerable.Range( 0, numLod0 ).Select( One ).ToArray();
		var list = new List<Vector4>( numLod0 );
		for ( var f = 0; f < numFixups; f++ )
		{
			var o = fixupStart + f * 12;
			if ( BitConverter.ToInt32( vvd, o ) < 0 ) continue;
			var src = BitConverter.ToInt32( vvd, o + 4 );
			for ( var i = 0; i < BitConverter.ToInt32( vvd, o + 8 ); i++ ) list.Add( One( src + i ) );
		}
		return list.ToArray();
	}

	public static (Vector3 P, Vector3 N, Vector2 Uv, int Bone)[] ReadVvd( byte[] vvd )
	{
		var numLod0 = BitConverter.ToInt32( vvd, 16 );
		var numFixups = BitConverter.ToInt32( vvd, 48 );
		var fixupStart = BitConverter.ToInt32( vvd, 52 );
		var dataStart = BitConverter.ToInt32( vvd, 56 );
		(Vector3, Vector3, Vector2, int) Vert( int i )
		{
			var w = dataStart + i * 48;
			// the strongest bone weight decides which bone moves the vertex (props are rigid)
			int best = 0; for ( var k = 1; k < Math.Min( (int)vvd[w + 15], 3 ); k++ ) if ( BitConverter.ToSingle( vvd, w + k * 4 ) > BitConverter.ToSingle( vvd, w + best * 4 ) ) best = k;
			var bone = vvd[w + 12 + best];
			var o = w + 16;
			Vector3 V( int a ) => new( BitConverter.ToSingle( vvd, a ), BitConverter.ToSingle( vvd, a + 4 ), BitConverter.ToSingle( vvd, a + 8 ) );
			return (V( o ), V( o + 12 ), new Vector2( BitConverter.ToSingle( vvd, o + 24 ), BitConverter.ToSingle( vvd, o + 28 ) ), bone);
		}
		var list = new List<(Vector3, Vector3, Vector2, int)>( numLod0 );
		if ( numFixups == 0 )
			for ( var i = 0; i < numLod0; i++ ) list.Add( Vert( i ) );
		else
			for ( var f = 0; f < numFixups; f++ )
			{
				var o = fixupStart + f * 12;
				var lod = BitConverter.ToInt32( vvd, o );
				if ( lod < 0 ) continue; // LOD 0 keeps every fixup with lod >= 0
				var src = BitConverter.ToInt32( vvd, o + 4 ); var n = BitConverter.ToInt32( vvd, o + 8 );
				for ( var i = 0; i < n; i++ ) list.Add( Vert( src + i ) );
			}
		return list.ToArray();
	}

	/// <summary>A static prop's GMod lighting: vrad's colour for each vertex (sp_N.vhv), with where the vertex is and faces in
	/// the model. Null when the files don't match.</summary>
	public List<(Vector3 P, Vector3 N, Vector3 Light)>? StaticLighting( string mdlPath, byte[] vhv )
	{
		var basePath = mdlPath.EndsWith( ".mdl" ) ? mdlPath[..^4] : mdlPath;
		var mdl = content.Read( basePath + ".mdl" );
		var vvd = content.Read( basePath + ".vvd" );
		var vtx = content.Read( basePath + ".dx90.vtx" ) ?? content.Read( basePath + ".vtx" ) ?? content.Read( basePath + ".dx80.vtx" ) ?? content.Read( basePath + ".sw.vtx" );
		if ( mdl is null || vvd is null || vtx is null || vhv.Length < 40 ) return null;
		var verts = ReadVvd( vvd );
		var skinning = BonePose.Build( mdl );
		if ( skinning is not null )
			for ( var i = 0; i < verts.Length; i++ )
			{
				var (p0, n0, uv0, b0) = verts[i];
				if ( b0 < skinning.Length ) verts[i] = (skinning[b0].Point( p0 ), Vector3.Normalize( skinning[b0].Dir( n0 ) ), uv0, b0);
			}
		var numMeshesVhv = BitConverter.ToInt32( vhv, 20 );
		var vertexSize = BitConverter.ToInt32( vhv, 12 );
		if ( vertexSize != 4 || numMeshesVhv <= 0 ) return null;

		var vtxBodyParts = BitConverter.ToInt32( vtx, 28 );
		var vtxBodyOffset = BitConverter.ToInt32( vtx, 32 );
		int numBodyParts = BitConverter.ToInt32( mdl, 232 ), bodyPartIdx = BitConverter.ToInt32( mdl, 236 );
		var mdlVersion = BitConverter.ToInt32( mdl, 4 );
		var samples = new List<(Vector3, Vector3, Vector3)>();
		var entry = 0;
		// vrad's order: body part, model, LOD, mesh, strip group; one vertex colour per strip group vertex
		for ( var bp = 0; bp < Math.Min( numBodyParts, vtxBodyParts ); bp++ )
		{
			var bpo = bodyPartIdx + bp * 16;
			var numModels = BitConverter.ToInt32( mdl, bpo + 4 );
			var modelIdx = bpo + BitConverter.ToInt32( mdl, bpo + 12 );
			var vbp = vtxBodyOffset + bp * 8;
			var vNumModels = BitConverter.ToInt32( vtx, vbp );
			var vModelOff = vbp + BitConverter.ToInt32( vtx, vbp + 4 );
			for ( var mdlI = 0; mdlI < Math.Min( numModels, vNumModels ); mdlI++ )
			{
				var mo = modelIdx + mdlI * 148;
				var numMeshes = BitConverter.ToInt32( mdl, mo + 72 );
				var meshIdx = mo + BitConverter.ToInt32( mdl, mo + 76 );
				var modelVertStart = BitConverter.ToInt32( mdl, mo + 84 ) / 48;
				var vmo = vModelOff + mdlI * 8;
				var vNumLods = BitConverter.ToInt32( vtx, vmo );
				var lodBase = vmo + BitConverter.ToInt32( vtx, vmo + 4 );
				for ( var lod = 0; lod < vNumLods; lod++ )
				{
					var lodOff = lodBase + lod * 12;
					var vMeshOff = lodOff + BitConverter.ToInt32( vtx, lodOff + 4 );
					for ( var m = 0; m < numMeshes; m++ )
					{
						var meshVertOffset = BitConverter.ToInt32( mdl, meshIdx + m * 116 + 12 );
						var vm = vMeshOff + m * 9;
						var numSG = BitConverter.ToInt32( vtx, vm );
						var sgOff = vm + BitConverter.ToInt32( vtx, vm + 4 );
						var sgSize = StripGroupSize( vtx, sgOff, numSG, mdlVersion );
						for ( var g = 0; g < numSG; g++ )
						{
							if ( entry >= numMeshesVhv ) return null;
							var hdr = 40 + entry * 28;
							entry++;
							var sg = sgOff + g * sgSize;
							var nVerts = BitConverter.ToInt32( vtx, sg );
							var vertOff = sg + BitConverter.ToInt32( vtx, sg + 4 );
							int hLod = BitConverter.ToInt32( vhv, hdr ), hCount = BitConverter.ToInt32( vhv, hdr + 4 ), hOff = BitConverter.ToInt32( vhv, hdr + 8 );
							if ( hCount != nVerts || hLod != lod ) return null;
							if ( lod != 0 ) continue;
							for ( var k = 0; k < nVerts && hOff + k * 4 + 3 < vhv.Length; k++ )
							{
								var gi = modelVertStart + meshVertOffset + BitConverter.ToUInt16( vtx, vertOff + k * 9 + 4 );
								if ( gi >= verts.Length ) continue;
								// b, g, r, a; vertex light space: (linear ^ 1/2.2) / 2 for overbright 2
								var o = hOff + k * 4;
								var c = new Vector3( Lin( vhv[o + 2] ), Lin( vhv[o + 1] ), Lin( vhv[o] ) );
								samples.Add( (verts[gi].P, verts[gi].N, c) );
							}
						}
					}
				}
			}
		}
		return samples;
	}

	/// <summary>The ambient cube, in s&box order +X +Y +Z -X -Y -Z, that lights a prop closest to its own vertex colours,
	/// plus the vertices' world bounds.</summary>
	public static (Vector3 Mins, Vector3 Maxs, Vector3[] Cube)? LightCube( IEnumerable<(Vector3 P, Vector3 N, Vector3 Light)> samples, Quaternion rot, Vector3 origin, float scale )
	{
		var faceSum = new Vector3[6];
		var faceW = new float[6];
		var mins = new Vector3( float.MaxValue ); var maxs = new Vector3( float.MinValue );
		foreach ( var (p, normal, c) in samples )
		{
			var n = Vector3.Transform( normal, rot );
			var wp = origin + Vector3.Transform( p * scale, rot );
			mins = Vector3.Min( mins, wp ); maxs = Vector3.Max( maxs, wp );
			var sq = n * n;
			// Source's ambient cube: each axis' face on the normal's side, weighted by the squared component
			int fx = n.X >= 0 ? 0 : 3, fy = n.Y >= 0 ? 1 : 4, fz = n.Z >= 0 ? 2 : 5;
			faceSum[fx] += c * sq.X; faceW[fx] += sq.X;
			faceSum[fy] += c * sq.Y; faceW[fy] += sq.Y;
			faceSum[fz] += c * sq.Z; faceW[fz] += sq.Z;
		}
		var totalW = 0f; var total = Vector3.Zero;
		for ( var f = 0; f < 6; f++ ) { total += faceSum[f]; totalW += faceW[f]; }
		if ( totalW <= 0 ) return null;
		var mean = total / totalW;
		var cube = new Vector3[6];
		// faces the model barely shows take the average, like GMod would never sample them
		for ( var f = 0; f < 6; f++ ) cube[f] = faceW[f] > 1 ? faceSum[f] / faceW[f] : mean;
		return (mins, maxs, cube);
	}

	readonly Dictionary<string, List<ModelPiece>> pieces = new( StringComparer.Ordinal );
	// a static prop bigger than this is lit in pieces about this big
	const float PieceSize = 512;
	const int MaxPieces = 64;

	/// <summary>A big model cut into pieces, for a static prop whose own lighting differs from one end to the other: s&box
	/// lights a model by one ambient cube, so a building in one piece would be as dark at its lamps as at its back. Cut
	/// between parts that don't touch where it can be, so that no seam shows. Empty when the model is small.</summary>
	public List<ModelPiece> Pieces( string vmdlRel, float scale )
	{
		if ( pieces.TryGetValue( vmdlRel, out var known ) ) return known;
		var result = pieces[vmdlRel] = [];
		if ( Shape( vmdlRel ) is not { } shape ) return result;
		var extent = (shape.Maxs - shape.Mins) * scale;
		if ( MathF.Max( extent.X, MathF.Max( extent.Y, extent.Z ) ) <= PieceSize * 1.5f ) return result;
		if ( System.Text.RegularExpressions.Regex.Match( File.ReadAllText( Path.Combine( assetsRoot, vmdlRel ) ), "filename = \"(.+?\\.obj)\"" ) is not { Success: true } m ) return result;
		var objPath = Path.Combine( assetsRoot, m.Groups[1].Value );

		var pos = new List<Vector3>();
		List<string> vLines = [], vnLines = [], vtLines = [];
		var faces = new List<(string Use, int[] V)>();
		var use = "";
		foreach ( var line in File.ReadLines( objPath ) )
		{
			if ( line.StartsWith( "usemtl " ) ) { use = line; continue; }
			if ( line.StartsWith( "f " ) )
			{
				faces.Add( (use, line.Split( ' ', StringSplitOptions.RemoveEmptyEntries ).Skip( 1 ).Select( c => int.Parse( c[..c.IndexOf( '/' )], Inv ) - 1 ).ToArray()) );
				continue;
			}
			// a vertex's position, normal and texture coordinate share one number
			if ( line.StartsWith( "vn " ) ) vnLines.Add( line );
			else if ( line.StartsWith( "vt " ) ) vtLines.Add( line );
			else if ( line.StartsWith( "v " ) )
			{
				vLines.Add( line );
				// the .obj is y up: its y z x are the model's
				var t = line.Split( ' ' );
				pos.Add( new Vector3( float.Parse( t[3], Inv ), float.Parse( t[1], Inv ), float.Parse( t[2], Inv ) ) );
			}
		}
		if ( vnLines.Count != pos.Count || vtLines.Count != pos.Count ) return result;

		// parts: triangles joined through corners at the same spot
		var spot = new Dictionary<(int, int, int), int>();
		var parent = new int[pos.Count];
		for ( var i = 0; i < pos.Count; i++ )
		{
			var k = PointKey( pos[i] );
			if ( !spot.TryGetValue( k, out var first ) ) spot[k] = first = i;
			parent[i] = first;
		}
		int Find( int i ) { while ( parent[i] != i ) i = parent[i] = parent[parent[i]]; return i; }
		foreach ( var f in faces ) for ( var i = 1; i < f.V.Length; i++ ) parent[Find( f.V[i] )] = Find( f.V[0] );
		var box = new Dictionary<int, (Vector3 Min, Vector3 Max)>();
		foreach ( var f in faces )
			foreach ( var v in f.V )
			{
				var r = Find( v );
				var b = box.TryGetValue( r, out var had ) ? had : (new Vector3( float.MaxValue ), new Vector3( float.MinValue ));
				box[r] = (Vector3.Min( b.Item1, pos[v] ), Vector3.Max( b.Item2, pos[v] ));
			}

		// small parts go by where their middle is; a part much bigger than a piece is cut across
		List<List<int>> groups;
		var cell = PieceSize / scale;
		for ( ; ; cell *= 1.5f )
		{
			var byCell = new Dictionary<(int, int, int, int), List<int>>();
			for ( var i = 0; i < faces.Count; i++ )
			{
				var r = Find( faces[i].V[0] );
				var size = box[r].Max - box[r].Min;
				var big = MathF.Max( size.X, MathF.Max( size.Y, size.Z ) ) > cell * 3;
				var at = big ? faces[i].V.Aggregate( Vector3.Zero, ( a, v ) => a + pos[v] ) / faces[i].V.Length : (box[r].Min + box[r].Max) / 2;
				var c = at / (big ? cell * 2 : cell);
				var key = ((int)MathF.Floor( c.X ), (int)MathF.Floor( c.Y ), (int)MathF.Floor( c.Z ), big ? r + 1 : 0);
				if ( !byCell.TryGetValue( key, out var list ) ) byCell[key] = list = [];
				list.Add( i );
			}
			groups = byCell.Values.ToList();
			if ( groups.Count <= MaxPieces ) break;
		}
		// s&box tells them apart by the middle of their boxes: those that share one stay together
		for ( var i = 0; i < groups.Count; i++ )
			for ( var j = groups.Count - 1; j > i; j-- )
				if ( Vector3.Distance( Middle( groups[i] ), Middle( groups[j] ) ) * scale < 2 ) { groups[i].AddRange( groups[j] ); groups.RemoveAt( j ); }
		if ( groups.Count < 2 ) return result;

		Vector3 Middle( List<int> g )
		{
			var lo = new Vector3( float.MaxValue ); var hi = new Vector3( float.MinValue );
			foreach ( var i in g ) foreach ( var v in faces[i].V ) { lo = Vector3.Min( lo, pos[v] ); hi = Vector3.Max( hi, pos[v] ); }
			return (lo + hi) / 2;
		}

		var materials = ModelMaterials( vmdlRel ).Select( x => x.Vmat ).ToList();
		for ( var g = 0; g < groups.Count; g++ )
		{
			var obj = new StringBuilder( "# part of a Source model, by MapPorter\n" ); var tris = new StringBuilder();
			var number = new Dictionary<int, int>();
			string? last = null;
			foreach ( var i in groups[g].Order() )
			{
				if ( faces[i].Use != last ) tris.Append( last = faces[i].Use ).Append( '\n' );
				tris.Append( 'f' );
				foreach ( var v in faces[i].V )
				{
					if ( !number.TryGetValue( v, out var n ) )
					{
						number[v] = n = number.Count + 1;
						obj.Append( vLines[v] ).Append( '\n' ).Append( vnLines[v] ).Append( '\n' ).Append( vtLines[v] ).Append( '\n' );
					}
					tris.Append( $" {n}/{n}/{n}" );
				}
				tris.Append( '\n' );
			}
			obj.Append( tris );
			var rel = $"{vmdlRel[..^5]}_piece{g}";
			var objOut = Path.Combine( assetsRoot, rel + ".obj" ); var vmdlOut = Path.Combine( assetsRoot, rel + ".vmdl" );
			if ( !File.Exists( objOut ) || File.ReadAllText( objOut ) != obj.ToString() || !File.Exists( vmdlOut ) )
			{
				File.WriteAllText( objOut, obj.ToString() );
				WriteVmdl( vmdlOut, rel + ".obj", materials, false, "default", false );
				ModelsWritten++;
			}
			result.Add( new ModelPiece( rel + ".vmdl", groups[g].SelectMany( i => faces[i].V ).Select( v => PointKey( pos[v] ) ).ToHashSet() ) );
		}
		return result;
	}

	/// <summary>A point of a model, the same for vertices that sit on one another.</summary>
	public static (int, int, int) PointKey( Vector3 p ) => ((int)MathF.Round( p.X * 16 ), (int)MathF.Round( p.Y * 16 ), (int)MathF.Round( p.Z * 16 ));

	readonly Dictionary<string, bool> normalMapped = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Whether any material of a model, in any of its skins, has a normal map or phong shading: the engine then
	/// leaves out vrad's per-vertex lighting (STUDIOHDR_FLAGS_USES_BUMPMAPPING).</summary>
	public bool UsesNormalMap( string mdlPath )
	{
		if ( normalMapped.TryGetValue( mdlPath, out var known ) ) return known;
		var found = false;
		if ( content.Read( mdlPath.EndsWith( ".mdl" ) ? mdlPath : mdlPath + ".mdl" ) is { } mdl )
		{
			var (cds, textures) = Scanner.MdlMaterials( mdl );
			foreach ( var t in textures )
				foreach ( var cd in cds.Count > 0 ? cds : [""] )
				{
					if ( mats.HasNormalMap( Paths.Norm( cd.Length > 0 ? cd.TrimEnd( '/' ) + "/" + t : t ) ) is not { } has ) continue;
					found |= has;
					break;
				}
		}
		return normalMapped[mdlPath] = found;
	}

	/// <summary>A model's illumination origin and hull, from its .mdl header.</summary>
	public (Vector3 Illum, Vector3 Mins, Vector3 Maxs)? Bounds( string mdlPath )
	{
		var mdl = content.Read( mdlPath.EndsWith( ".mdl" ) ? mdlPath : mdlPath + ".mdl" );
		if ( mdl is null || mdl.Length < 152 ) return null;
		Vector3 V( int o ) => new( BitConverter.ToSingle( mdl, o ), BitConverter.ToSingle( mdl, o + 4 ), BitConverter.ToSingle( mdl, o + 8 ) );
		// view bounds when set (they cover the visible model), else the hull
		var vmin = V( 128 ); var vmax = V( 140 );
		if ( vmin == Vector3.Zero && vmax == Vector3.Zero ) { vmin = V( 104 ); vmax = V( 116 ); }
		return (V( 92 ), vmin, vmax);
	}

	readonly Dictionary<string, ModelShape?> shapes = new( StringComparer.Ordinal );

	/// <summary>The geometry s&box draws for a converted model: the exact centre of its box (s&box picks an object's light
	/// probe volume by that point) and vertices to light it at.</summary>
	public ModelShape? Shape( string vmdlRel )
	{
		if ( shapes.TryGetValue( vmdlRel, out var known ) ) return known;
		ModelShape? shape = null;
		var vmdl = Path.Combine( assetsRoot, vmdlRel );
		if ( File.Exists( vmdl ) && System.Text.RegularExpressions.Regex.Match( File.ReadAllText( vmdl ), "filename = \"(.+?\\.obj)\"" ) is { Success: true } m
			&& Path.Combine( assetsRoot, m.Groups[1].Value ) is { } obj && File.Exists( obj ) )
		{
			var pos = new List<Vector3>(); var nrm = new List<Vector3>(); var used = new SortedSet<int>();
			foreach ( var line in File.ReadLines( obj ) )
			{
				if ( line.StartsWith( "v " ) || line.StartsWith( "vn " ) )
				{
					// the .obj is y up: its y z x are the model's
					var t = line.Split( ' ' );
					(line[1] == 'n' ? nrm : pos).Add( new Vector3( float.Parse( t[3], Inv ), float.Parse( t[1], Inv ), float.Parse( t[2], Inv ) ) );
				}
				else if ( line.StartsWith( "f " ) )
					foreach ( var c in line.Split( ' ' ).Skip( 1 ) ) used.Add( int.Parse( c[..c.IndexOf( '/' )], Inv ) - 1 );
			}
			if ( used.Count > 0 && nrm.Count == pos.Count )
			{
				var min = new Vector3( float.MaxValue ); var max = new Vector3( float.MinValue );
				foreach ( var i in used ) { min = Vector3.Min( min, pos[i] ); max = Vector3.Max( max, pos[i] ); }
				var all = used.ToArray();
				var step = Math.Max( 1, all.Length / 256 );
				var pick = new List<(Vector3 P, Vector3 N)>();
				for ( var i = 0; i < all.Length; i += step ) pick.Add( (pos[all[i]], nrm[all[i]]) );
				shape = new ModelShape( min, max, pick );
			}
		}
		return shapes[vmdlRel] = shape;
	}

	static float Lin( byte v ) => MathF.Pow( v * 2f / 255f, 2.2f );

	(string Obj, List<string> Materials)? BuildObj( byte[] mdl, byte[] vvd, byte[] vtx, int skin, int partBone = -1, Func<Vector3, bool>? dropTri = null )
	{
		var verts = ReadVvd( vvd );
		var vertBone = verts.Select( v => v.Bone ).ToArray();
		// pose the vertices the way Source draws the model: bones at frame 0 of its idle animation
		var skinning = partBone >= 0 ? null : BonePose.Build( mdl );
		if ( partBone >= 0 )
		{
			// one moving part: its vertices in its bone's own space, so the part can follow the bone
			var p2b = BonePose.PoseToBone( mdl );
			if ( p2b is null || partBone >= p2b.Length ) return null;
			for ( var i = 0; i < verts.Length; i++ )
			{
				var (p0, n0, uv0, b0) = verts[i];
				verts[i] = (p2b[partBone].Point( p0 ), Vector3.Normalize( p2b[partBone].Dir( n0 ) ), uv0, b0);
			}
		}
		if ( skinning is not null )
			for ( var i = 0; i < verts.Length; i++ )
			{
				var (p0, n0, uv0, b0) = verts[i];
				if ( b0 < skinning.Length ) verts[i] = (skinning[b0].Point( p0 ), Vector3.Normalize( skinning[b0].Dir( n0 ) ), uv0, b0);
			}

		// materials: texture names + cd paths, through the skin table
		int numTex = BitConverter.ToInt32( mdl, 204 ), texIdx = BitConverter.ToInt32( mdl, 208 );
		int numCd = BitConverter.ToInt32( mdl, 212 ), cdIdx = BitConverter.ToInt32( mdl, 216 );
		int numSkinRef = BitConverter.ToInt32( mdl, 220 ), numFamilies = BitConverter.ToInt32( mdl, 224 ), skinIdx = BitConverter.ToInt32( mdl, 228 );
		var cds = Enumerable.Range( 0, Math.Clamp( numCd, 0, 64 ) ).Select( i => Paths.Norm( CStr( mdl, BitConverter.ToInt32( mdl, cdIdx + i * 4 ) ) ) ).ToList();
		var texNames = Enumerable.Range( 0, Math.Clamp( numTex, 0, 1024 ) ).Select( i => { var b = texIdx + i * 64; return Paths.Norm( CStr( mdl, b + BitConverter.ToInt32( mdl, b ) ) ); } ).ToList();
		if ( skin >= numFamilies ) skin = 0;
		int SkinTex( int matIndex ) => numSkinRef > 0 && matIndex < numSkinRef ? BitConverter.ToInt16( mdl, skinIdx + (skin * numSkinRef + matIndex) * 2 ) : matIndex;
		var vmatCache = new Dictionary<int, string>();
		string Vmat( int tex )
		{
			if ( vmatCache.TryGetValue( tex, out var v ) ) return v;
			var t = tex >= 0 && tex < texNames.Count ? texNames[tex] : "";
			var candidates = (cds.Count > 0 ? cds : [""]).Select( cd => Paths.Norm( $"{cd}/{t}" ) ).ToList();
			var mat = candidates.FirstOrDefault( c => content.Find( Paths.WithExt( "materials/" + c, ".vmt" ) ) is not null ) ?? candidates[0];
			return vmatCache[tex] = mats.Get( mat );
		}

		// .vtx header: version, vertCacheSize, maxBonesPerStrip(2), maxBonesPerTri(2), maxBonesPerVert, checksum, numLODs, matReplOffset, numBodyParts, bodyPartOffset
		var vtxBodyParts = BitConverter.ToInt32( vtx, 28 );
		var vtxBodyOffset = BitConverter.ToInt32( vtx, 32 );
		int numBodyParts = BitConverter.ToInt32( mdl, 232 ), bodyPartIdx = BitConverter.ToInt32( mdl, 236 );
		var mdlVersion = BitConverter.ToInt32( mdl, 4 );

		// s&box reads OBJ as Y-up and maps OBJ (a, b, c) to (c, a, b), so Source (x, y, z) is written as (y, z, x)
		var sb = new StringBuilder( "# converted from a Source model by MapPorter\n" );
		foreach ( var (p, n, uv, _) in verts )
		{
			sb.Append( "v " ).Append( F( p.Y ) ).Append( ' ' ).Append( F( p.Z ) ).Append( ' ' ).Append( F( p.X ) ).Append( '\n' );
			sb.Append( "vn " ).Append( F( n.Y ) ).Append( ' ' ).Append( F( n.Z ) ).Append( ' ' ).Append( F( n.X ) ).Append( '\n' );
			sb.Append( "vt " ).Append( F( uv.X ) ).Append( ' ' ).Append( F( 1 - uv.Y ) ).Append( '\n' );
		}
		var materials = new List<string>();
		var faces = new Dictionary<int, StringBuilder>();
		var tris = 0;
		var extra = new List<(Vector3 P, Vector3 N, Vector2 Uv)>();
		int Add( (Vector3 P, Vector3 N, Vector2 Uv) v ) { extra.Add( v ); return verts.Length + extra.Count; }
		(Vector3, Vector3, Vector2) Mid( (Vector3 P, Vector3 N, Vector2 Uv) a, (Vector3 P, Vector3 N, Vector2 Uv) b )
			=> ((a.P + b.P) / 2, Vector3.Normalize( a.N + b.N + new Vector3( 1e-6f ) ), (a.Uv + b.Uv) / 2);
		void CutTri( (Vector3 P, Vector3 N, Vector2 Uv) a, (Vector3 P, Vector3 N, Vector2 Uv) b, (Vector3 P, Vector3 N, Vector2 Uv) c, int depth, StringBuilder fsb )
		{
			var longest = MathF.Max( Vector3.Distance( a.P, b.P ), MathF.Max( Vector3.Distance( b.P, c.P ), Vector3.Distance( c.P, a.P ) ) );
			if ( depth < 5 && longest > 128 )
			{
				var ab = Mid( a, b ); var bc = Mid( b, c ); var ca = Mid( c, a );
				CutTri( a, ab, ca, depth + 1, fsb ); CutTri( ab, b, bc, depth + 1, fsb ); CutTri( ca, bc, c, depth + 1, fsb ); CutTri( ab, bc, ca, depth + 1, fsb );
				return;
			}
			if ( dropTri!( (a.P + b.P + c.P) / 3 ) ) { Dropped++; return; }
			fsb.Append( "f" );
			foreach ( var k in new[] { Add( a ), Add( b ), Add( c ) } ) fsb.Append( ' ' ).Append( k ).Append( '/' ).Append( k ).Append( '/' ).Append( k );
			fsb.Append( '\n' );
			tris++;
		}
		for ( var bp = 0; bp < Math.Min( numBodyParts, vtxBodyParts ); bp++ )
		{
			var bpo = bodyPartIdx + bp * 16;
			var numModels = BitConverter.ToInt32( mdl, bpo + 4 );
			var modelIdx = bpo + BitConverter.ToInt32( mdl, bpo + 12 );
			var vbp = vtxBodyOffset + bp * 8;
			var vNumModels = BitConverter.ToInt32( vtx, vbp );
			var vModelOff = vbp + BitConverter.ToInt32( vtx, vbp + 4 );
			if ( numModels == 0 || vNumModels == 0 ) continue;
			// default body: the first model of each body part
			var mo = modelIdx;
			var numMeshes = BitConverter.ToInt32( mdl, mo + 72 );
			var meshIdx = mo + BitConverter.ToInt32( mdl, mo + 76 );
			var modelVertStart = BitConverter.ToInt32( mdl, mo + 84 ) / 48;
			var vmo = vModelOff;
			var vNumLods = BitConverter.ToInt32( vtx, vmo );
			if ( vNumLods == 0 ) continue;
			var lodOff = vmo + BitConverter.ToInt32( vtx, vmo + 4 );
			var vNumMeshes = BitConverter.ToInt32( vtx, lodOff );
			var vMeshOff = lodOff + BitConverter.ToInt32( vtx, lodOff + 4 );
			for ( var m = 0; m < Math.Min( numMeshes, vNumMeshes ); m++ )
			{
				var mso = meshIdx + m * 116;
				var material = BitConverter.ToInt32( mdl, mso );
				var meshVertOffset = BitConverter.ToInt32( mdl, mso + 12 );
				var vm = vMeshOff + m * 9;
				var numSG = BitConverter.ToInt32( vtx, vm );
				var sgOff = vm + BitConverter.ToInt32( vtx, vm + 4 );
				var sgSize = StripGroupSize( vtx, sgOff, numSG, mdlVersion );
				var vmat = Vmat( SkinTex( material ) );
				var mi = materials.IndexOf( vmat );
				if ( mi < 0 ) { materials.Add( vmat ); mi = materials.Count - 1; }
				if ( !faces.TryGetValue( mi, out var fsb ) ) faces[mi] = fsb = new StringBuilder();
				for ( var g = 0; g < numSG; g++ )
				{
					var sg = sgOff + g * sgSize;
					var nVerts = BitConverter.ToInt32( vtx, sg );
					var vertOff = sg + BitConverter.ToInt32( vtx, sg + 4 );
					var nIdx = BitConverter.ToInt32( vtx, sg + 8 );
					var idxOff = sg + BitConverter.ToInt32( vtx, sg + 12 );
					int Global( int local )
					{
						var orig = BitConverter.ToUInt16( vtx, vertOff + local * 9 + 4 );
						return modelVertStart + meshVertOffset + orig;
					}
					for ( var i = 0; i + 2 < nIdx; i += 3 )
					{
						int a = BitConverter.ToUInt16( vtx, idxOff + i * 2 ), b = BitConverter.ToUInt16( vtx, idxOff + (i + 1) * 2 ), c = BitConverter.ToUInt16( vtx, idxOff + (i + 2) * 2 );
						if ( a >= nVerts || b >= nVerts || c >= nVerts ) continue;
						int ga = Global( a ), gb = Global( b ), gc = Global( c );
						if ( ga >= verts.Length || gb >= verts.Length || gc >= verts.Length ) continue;
						if ( partBone >= 0 && vertBone[ga] != partBone ) continue;
						if ( dropTri is not null )
						{
							// cut finely: big triangles are split (up to 4^5 pieces, down to ~128 units) so only the part
							// that must go is dropped
							CutTri( (verts[ga].P, verts[ga].N, verts[ga].Uv), (verts[gc].P, verts[gc].N, verts[gc].Uv), (verts[gb].P, verts[gb].N, verts[gb].Uv), 0, fsb );
							continue;
						}
						// Source winds clockwise; OBJ expects counter-clockwise
						fsb.Append( "f" );
						foreach ( var gi in new[] { ga, gc, gb } ) { var k = gi + 1; fsb.Append( ' ' ).Append( k ).Append( '/' ).Append( k ).Append( '/' ).Append( k ); }
						fsb.Append( '\n' );
						tris++;
					}
				}
			}
		}
		foreach ( var (p, n, uv) in extra )
		{
			sb.Append( "v " ).Append( F( p.Y ) ).Append( ' ' ).Append( F( p.Z ) ).Append( ' ' ).Append( F( p.X ) ).Append( '\n' );
			sb.Append( "vn " ).Append( F( n.Y ) ).Append( ' ' ).Append( F( n.Z ) ).Append( ' ' ).Append( F( n.X ) ).Append( '\n' );
			sb.Append( "vt " ).Append( F( uv.X ) ).Append( ' ' ).Append( F( 1 - uv.Y ) ).Append( '\n' );
		}
		foreach ( var (mi, fsb) in faces ) if ( fsb.Length > 0 ) sb.Append( "usemtl mat" ).Append( mi ).Append( '\n' ).Append( fsb );
		return tris > 0 ? (sb.ToString(), materials) : null;
	}

	/// <summary>Strip group headers are 25 bytes, or 33 in some newer builds; pick the one whose offsets make sense.</summary>
	public static int StripGroupSize( byte[] vtx, int sgOff, int numSG, int mdlVersion )
	{
		if ( numSG <= 1 ) return 25;
		bool Ok( int size )
		{
			for ( var g = 0; g < numSG; g++ )
			{
				var sg = sgOff + g * size;
				if ( sg + 25 > vtx.Length ) return false;
				var nVerts = BitConverter.ToInt32( vtx, sg ); var nIdx = BitConverter.ToInt32( vtx, sg + 8 );
				var vo = sg + BitConverter.ToInt32( vtx, sg + 4 ); var io = sg + BitConverter.ToInt32( vtx, sg + 12 );
				if ( nVerts < 0 || nIdx < 0 || nIdx % 3 != 0 || vo < 0 || io < 0 || vo + nVerts * 9 > vtx.Length || io + nIdx * 2 > vtx.Length ) return false;
			}
			return true;
		}
		return Ok( 25 ) ? 25 : Ok( 33 ) ? 33 : 25;
	}

	static string F( float v ) => (MathF.Abs( v ) < 1e-6f ? 0 : v).ToString( "0.######", Inv );
}

/// <summary>Bone transforms of a Source model at frame 0 of its idle animation, combined with each bone's
/// poseToBone, so a .vvd vertex goes to where the game draws it.</summary>
sealed class BonePose
{
	public float[] M = new float[12]; // 3x4 row-major

	public Vector3 Point( Vector3 v ) => new( M[0] * v.X + M[1] * v.Y + M[2] * v.Z + M[3], M[4] * v.X + M[5] * v.Y + M[6] * v.Z + M[7], M[8] * v.X + M[9] * v.Y + M[10] * v.Z + M[11] );
	public Vector3 Dir( Vector3 v ) => new( M[0] * v.X + M[1] * v.Y + M[2] * v.Z, M[4] * v.X + M[5] * v.Y + M[6] * v.Z, M[8] * v.X + M[9] * v.Y + M[10] * v.Z );

	static float[] Mul( float[] a, float[] b )
	{
		var r = new float[12];
		for ( var i = 0; i < 3; i++ )
		{
			for ( var j = 0; j < 4; j++ )
				r[i * 4 + j] = a[i * 4] * b[j] + a[i * 4 + 1] * b[4 + j] + a[i * 4 + 2] * b[8 + j];
			r[i * 4 + 3] += a[i * 4 + 3];
		}
		return r;
	}

	static float[] FromQuat( Quaternion q, Vector3 t ) => [
		1 - 2 * (q.Y * q.Y + q.Z * q.Z), 2 * (q.X * q.Y - q.W * q.Z), 2 * (q.X * q.Z + q.W * q.Y), t.X,
		2 * (q.X * q.Y + q.W * q.Z), 1 - 2 * (q.X * q.X + q.Z * q.Z), 2 * (q.Y * q.Z - q.W * q.X), t.Y,
		2 * (q.X * q.Z - q.W * q.Y), 2 * (q.Y * q.Z + q.W * q.X), 1 - 2 * (q.X * q.X + q.Y * q.Y), t.Z ];

	static Quaternion FromEuler( Vector3 e )
	{
		// Source AngleQuaternion( RadianEuler )
		float sr = MathF.Sin( e.X / 2 ), cr = MathF.Cos( e.X / 2 ), sp = MathF.Sin( e.Y / 2 ), cp = MathF.Cos( e.Y / 2 ), sy = MathF.Sin( e.Z / 2 ), cy = MathF.Cos( e.Z / 2 );
		return new Quaternion( sr * cp * cy - cr * sp * sy, cr * sp * cy + sr * cp * sy, cr * cp * sy - sr * sp * cy, cr * cp * cy + sr * sp * sy );
	}

	public static BonePose[]? PoseToBone( byte[] d )
	{
		int numBones = BitConverter.ToInt32( d, 156 ), boneIdx = BitConverter.ToInt32( d, 160 );
		if ( numBones <= 0 || numBones > 256 ) return null;
		var r = new BonePose[numBones];
		for ( var b = 0; b < numBones; b++ )
		{
			var o = boneIdx + b * 216;
			r[b] = new BonePose { M = Enumerable.Range( 0, 12 ).Select( i => BitConverter.ToSingle( d, o + 96 + i * 4 ) ).ToArray() };
		}
		return r;
	}

	public sealed record Bones( int[] Parent, Vector3[] Pos, Quaternion[] Rot, Vector3[] Euler, Vector3[] PosScale, Vector3[] RotScale );

	public static Bones? Skeleton( byte[] d )
	{
		int numBones = BitConverter.ToInt32( d, 156 ), boneIdx = BitConverter.ToInt32( d, 160 );
		if ( numBones <= 0 || numBones > 256 ) return null;
		float F( int at ) => BitConverter.ToSingle( d, at );
		Vector3 V3( int at ) => new( F( at ), F( at + 4 ), F( at + 8 ) );
		var sk = new Bones( new int[numBones], new Vector3[numBones], new Quaternion[numBones], new Vector3[numBones], new Vector3[numBones], new Vector3[numBones] );
		for ( var b = 0; b < numBones; b++ )
		{
			var o = boneIdx + b * 216;
			sk.Parent[b] = BitConverter.ToInt32( d, o + 4 );
			sk.Pos[b] = V3( o + 32 );
			sk.Rot[b] = new Quaternion( F( o + 44 ), F( o + 48 ), F( o + 52 ), F( o + 56 ) );
			sk.Euler[b] = V3( o + 60 );
			sk.PosScale[b] = V3( o + 72 );
			sk.RotScale[b] = V3( o + 84 );
		}
		return sk;
	}

	/// <summary>The model's sequences that are wanted (by name, any case), or "idle"-like ones, with every frame's bone
	/// transforms (parent-relative), decoded from the .mdl's own animation data.</summary>
	public static List<AnimSeq> Sequences( byte[] d, Bones sk, ISet<string> wanted )
	{
		var list = new List<AnimSeq>();
		int numSeq = BitConverter.ToInt32( d, 188 ), seqIdx = BitConverter.ToInt32( d, 192 );
		int numAnims = BitConverter.ToInt32( d, 180 ), animIdx = BitConverter.ToInt32( d, 184 );
		var n = sk.Parent.Length;
		for ( var q = 0; q < Math.Min( numSeq, 1024 ); q++ )
		{
			var so = seqIdx + q * 212;
			var label = CStr( d, so + BitConverter.ToInt32( d, so + 4 ) );
			if ( !wanted.Contains( label ) && !label.StartsWith( "idle", StringComparison.OrdinalIgnoreCase ) ) continue;
			var flags = BitConverter.ToInt32( d, so + 12 );
			var anim = BitConverter.ToInt16( d, so + BitConverter.ToInt32( d, so + 60 ) );
			if ( anim < 0 || anim >= numAnims ) continue;
			var ab = animIdx + anim * 100;
			var fps = BitConverter.ToSingle( d, ab + 8 );
			var frames = Math.Clamp( BitConverter.ToInt32( d, ab + 16 ), 1, 3000 );
			if ( BitConverter.ToInt32( d, ab + 52 ) != 0 ) continue; // stored in an external .ani block
			var pos = new Vector3[frames][]; var rot = new Quaternion[frames][];
			var ok = true;
			for ( var f = 0; f < frames && ok; f++ )
			{
				pos[f] = (Vector3[])sk.Pos.Clone(); rot[f] = (Quaternion[])sk.Rot.Clone();
				ok = DecodeFrame( d, ab, f, sk, pos[f], rot[f] );
			}
			if ( !ok ) continue;
			var moves = false;
			for ( var f = 1; f < frames && !moves; f++ )
				for ( var b = 0; b < n && !moves; b++ )
					if ( Vector3.Distance( pos[f][b], pos[0][b] ) > 0.01f || MathF.Abs( Quaternion.Dot( rot[f][b], rot[0][b] ) ) < 0.99999f ) moves = true;
			list.Add( new AnimSeq( label, fps > 0 ? fps : 30, (flags & 1) != 0, frames, pos, rot, moves ) );
		}
		return list;
	}

	/// <summary>The first frame of a sequence as the place of each bone in the model, by the bone's name, also when the
	/// animation is kept in the model's .ani file (as those of GMod's players are).</summary>
	public static Dictionary<string, Vector3>? Pose( byte[] d, byte[]? ani, string sequence )
	{
		if ( Skeleton( d ) is not { } sk ) return null;
		int numSeq = BitConverter.ToInt32( d, 188 ), seqIdx = BitConverter.ToInt32( d, 192 );
		int numAnims = BitConverter.ToInt32( d, 180 ), animIdx = BitConverter.ToInt32( d, 184 ), boneIdx = BitConverter.ToInt32( d, 160 );
		for ( var q = 0; q < numSeq; q++ )
		{
			var so = seqIdx + q * 212;
			if ( !CStr( d, so + BitConverter.ToInt32( d, so + 4 ) ).Equals( sequence, StringComparison.OrdinalIgnoreCase ) ) continue;
			var anim = BitConverter.ToInt16( d, so + BitConverter.ToInt32( d, so + 60 ) );
			if ( anim < 0 || anim >= numAnims ) return null;
			var pos = (Vector3[])sk.Pos.Clone(); var rot = (Quaternion[])sk.Rot.Clone();
			if ( !DecodeFrame( d, animIdx + anim * 100, 0, sk, pos, rot, ani ) ) return null;
			var result = new Dictionary<string, Vector3>( StringComparer.OrdinalIgnoreCase );
			for ( var b = 0; b < pos.Length; b++ )
			{
				if ( sk.Parent[b] is var par and >= 0 )
				{
					pos[b] = pos[par] + Vector3.Transform( pos[b], rot[par] );
					rot[b] = Quaternion.Normalize( rot[par] * rot[b] );
				}
				result[CStr( d, boneIdx + b * 216 + BitConverter.ToInt32( d, boneIdx + b * 216 ) )] = pos[b];
			}
			return result;
		}
		return null;
	}

	/// <summary>Where a model has an attachment, with its turn, in the model's own space.</summary>
	public static (Vector3 At, Quaternion Turn)? Attachment( byte[] d, string name )
	{
		if ( Skeleton( d ) is not { } sk ) return null;
		int n = BitConverter.ToInt32( d, 240 ), idx = BitConverter.ToInt32( d, 244 );
		for ( var i = 0; i < n; i++ )
		{
			var a = idx + i * 92;
			if ( !CStr( d, a + BitConverter.ToInt32( d, a ) ).Equals( name, StringComparison.OrdinalIgnoreCase ) ) continue;
			float M( int k ) => BitConverter.ToSingle( d, a + 12 + k * 4 );
			var at = new Vector3( M( 3 ), M( 7 ), M( 11 ) );
			// (System.Numerics keeps an axis in each row, Source in each column)
			var turn = Quaternion.CreateFromRotationMatrix( new Matrix4x4( M( 0 ), M( 4 ), M( 8 ), 0, M( 1 ), M( 5 ), M( 9 ), 0, M( 2 ), M( 6 ), M( 10 ), 0, 0, 0, 0, 1 ) );
			for ( var b = BitConverter.ToInt32( d, a + 8 ); b >= 0; b = sk.Parent[b] )
			{
				at = sk.Pos[b] + Vector3.Transform( at, sk.Rot[b] );
				turn = Quaternion.Normalize( sk.Rot[b] * turn );
			}
			return (at, turn);
		}
		return null;
	}

	/// <summary>Decodes a frame. An animation kept outside the .mdl is in one of the blocks of its .ani file.</summary>
	static bool DecodeFrame( byte[] d, int ab, int frame, Bones sk, Vector3[] pos, Quaternion[] rot, byte[]? ani = null )
	{
		var sectionFrames = BitConverter.ToInt32( d, ab + 84 );
		int p, block;
		if ( sectionFrames > 0 )
		{
			var sec = frame / sectionFrames;
			frame -= sec * sectionFrames;
			var so = ab + BitConverter.ToInt32( d, ab + 80 ) + sec * 8;
			block = BitConverter.ToInt32( d, so );
			p = BitConverter.ToInt32( d, so + 4 );
		}
		else
		{
			block = BitConverter.ToInt32( d, ab + 52 );
			p = BitConverter.ToInt32( d, ab + 56 );
		}
		if ( block == 0 ) p += ab;
		else
		{
			if ( ani is null ) return false;
			p += BitConverter.ToInt32( d, BitConverter.ToInt32( d, 356 ) + block * 8 );
			d = ani;
		}
		var n = sk.Parent.Length;
		for ( var guard = 0; guard < 512 && p > 0 && p + 4 <= d.Length; guard++ )
		{
			int bone = d[p], flags = d[p + 1], next = BitConverter.ToInt16( d, p + 2 );
			if ( bone < n )
			{
				var data = p + 4;
				var delta = (flags & 0x10) != 0;
				var posAt = data;
				if ( (flags & 0x02) != 0 )
				{
					int a1 = BitConverter.ToUInt16( d, data ), a2 = BitConverter.ToUInt16( d, data + 2 ), a3 = BitConverter.ToUInt16( d, data + 4 );
					float x = (a1 - 32768) / 32768f, y = (a2 - 32768) / 32768f, z = ((a3 & 0x7FFF) - 16384) / 16384f;
					var w = MathF.Sqrt( MathF.Max( 0, 1 - x * x - y * y - z * z ) );
					rot[bone] = new Quaternion( x, y, z, (a3 >> 15) != 0 ? -w : w );
					posAt += 6;
				}
				else if ( (flags & 0x20) != 0 )
				{
					var v = BitConverter.ToUInt64( d, data );
					float x = ((long)(v & 0x1FFFFF) - 1048576) / 1048576.5f, y = ((long)((v >> 21) & 0x1FFFFF) - 1048576) / 1048576.5f, z = ((long)((v >> 42) & 0x1FFFFF) - 1048576) / 1048576.5f;
					var w = MathF.Sqrt( MathF.Max( 0, 1 - x * x - y * y - z * z ) );
					rot[bone] = new Quaternion( x, y, z, (v >> 63) != 0 ? -w : w );
					posAt += 8;
				}
				else if ( (flags & 0x08) != 0 )
				{
					var e = delta ? Vector3.Zero : sk.Euler[bone];
					e += new Vector3( Anim( d, data, 0, frame ) * sk.RotScale[bone].X, Anim( d, data, 1, frame ) * sk.RotScale[bone].Y, Anim( d, data, 2, frame ) * sk.RotScale[bone].Z );
					rot[bone] = FromEuler( e );
					posAt += 6;
				}
				if ( (flags & 0x01) != 0 )
					pos[bone] = new Vector3( (float)BitConverter.ToHalf( d, posAt ), (float)BitConverter.ToHalf( d, posAt + 2 ), (float)BitConverter.ToHalf( d, posAt + 4 ) );
				else if ( (flags & 0x04) != 0 )
				{
					var b0 = delta ? Vector3.Zero : sk.Pos[bone];
					pos[bone] = b0 + new Vector3( Anim( d, posAt, 0, frame ) * sk.PosScale[bone].X, Anim( d, posAt, 1, frame ) * sk.PosScale[bone].Y, Anim( d, posAt, 2, frame ) * sk.PosScale[bone].Z );
				}
			}
			if ( next <= 0 ) break;
			p += next;
		}
		return true;
	}

	/// <summary>One frame of a run-length encoded animation channel (Source's ExtractAnimValue), as a raw short.</summary>
	static float Anim( byte[] d, int ptr, int axis, int frame )
	{
		var off = BitConverter.ToInt16( d, ptr + axis * 2 );
		if ( off <= 0 ) return 0;
		var at = ptr + off;
		var k = frame;
		for ( var guard = 0; guard < 10000; guard++ )
		{
			if ( at + 2 > d.Length ) return 0;
			int valid = d[at], total = d[at + 1];
			if ( total == 0 ) return 0;
			if ( total > k ) return valid > k ? BitConverter.ToInt16( d, at + 2 + k * 2 ) : BitConverter.ToInt16( d, at + valid * 2 );
			k -= total;
			at += (valid + 1) * 2;
		}
		return 0;
	}

	public static BonePose[]? Build( byte[] d )
	{
		try
		{
			int numBones = BitConverter.ToInt32( d, 156 ), boneIdx = BitConverter.ToInt32( d, 160 );
			if ( numBones <= 0 || numBones > 256 ) return null;
			float F( int at ) => BitConverter.ToSingle( d, at );
			Vector3 V3( int at ) => new( F( at ), F( at + 4 ), F( at + 8 ) );
			var pos = new Vector3[numBones]; var rot = new Quaternion[numBones];
			var parent = new int[numBones]; var p2b = new float[numBones][];
			for ( var b = 0; b < numBones; b++ )
			{
				var o = boneIdx + b * 216;
				parent[b] = BitConverter.ToInt32( d, o + 4 );
				pos[b] = V3( o + 32 );
				rot[b] = new Quaternion( F( o + 44 ), F( o + 48 ), F( o + 52 ), F( o + 56 ) );
				p2b[b] = Enumerable.Range( 0, 12 ).Select( i => F( o + 96 + i * 4 ) ).ToArray();
			}

			// frame 0 of the idle animation (or the first one) overrides the bind pose
			int numAnims = BitConverter.ToInt32( d, 180 ), animIdx = BitConverter.ToInt32( d, 184 );
			var pick = -1;
			for ( var a = 0; a < Math.Min( numAnims, 512 ); a++ )
			{
				var ab = animIdx + a * 100;
				var nm = CStr( d, ab + BitConverter.ToInt32( d, ab + 4 ) );
				if ( nm.Equals( "@idle", StringComparison.OrdinalIgnoreCase ) || nm.Equals( "idle", StringComparison.OrdinalIgnoreCase ) ) { pick = a; break; }
			}
			if ( pick < 0 && numAnims > 0 ) pick = 0;
			if ( pick >= 0 )
			{
				var ab = animIdx + pick * 100;
				var block = BitConverter.ToInt32( d, ab + 52 );
				var p = ab + BitConverter.ToInt32( d, ab + 56 );
				for ( var guard = 0; block == 0 && guard < 256 && p > 0 && p + 4 <= d.Length; guard++ )
				{
					int bone = d[p], flags = d[p + 1], next = BitConverter.ToInt16( d, p + 2 );
					if ( bone < numBones )
					{
						var bo = boneIdx + bone * 216;
						bool delta = (flags & 0x10) != 0;
						var data = p + 4;
						if ( (flags & 0x02) != 0 ) // Quaternion48
						{
							int a1 = BitConverter.ToUInt16( d, data ), a2 = BitConverter.ToUInt16( d, data + 2 ), a3 = BitConverter.ToUInt16( d, data + 4 );
							float x = (a1 - 32768) / 32768f, y = (a2 - 32768) / 32768f, z = ((a3 & 0x7FFF) - 16384) / 16384f;
							var w = MathF.Sqrt( MathF.Max( 0, 1 - x * x - y * y - z * z ) );
							rot[bone] = new Quaternion( x, y, z, (a3 >> 15) != 0 ? -w : w );
						}
						else if ( (flags & 0x20) != 0 ) // Quaternion64
						{
							var v = BitConverter.ToUInt64( d, data );
							float x = ((long)(v & 0x1FFFFF) - 1048576) / 1048576.5f, y = ((long)((v >> 21) & 0x1FFFFF) - 1048576) / 1048576.5f, z = ((long)((v >> 42) & 0x1FFFFF) - 1048576) / 1048576.5f;
							var w = MathF.Sqrt( MathF.Max( 0, 1 - x * x - y * y - z * z ) );
							rot[bone] = new Quaternion( x, y, z, (v >> 63) != 0 ? -w : w );
						}
						else if ( (flags & 0x08) != 0 ) // compressed euler
						{
							var e = delta ? Vector3.Zero : V3( bo + 60 );
							var sc = V3( bo + 84 );
							e += new Vector3( Value( d, data, 0 ) * sc.X, Value( d, data, 1 ) * sc.Y, Value( d, data, 2 ) * sc.Z );
							rot[bone] = FromEuler( e );
						}
						var posAt = data + ((flags & 0x02) != 0 ? 6 : 0) + ((flags & 0x20) != 0 ? 8 : 0);
						if ( (flags & 0x01) != 0 ) // Vector48
							pos[bone] = new Vector3( (float)BitConverter.ToHalf( d, posAt ), (float)BitConverter.ToHalf( d, posAt + 2 ), (float)BitConverter.ToHalf( d, posAt + 4 ) );
						else if ( (flags & 0x04) != 0 )
						{
							var vp = data + ((flags & 0x08) != 0 ? 6 : 0);
							var b0 = delta ? Vector3.Zero : V3( bo + 32 );
							var sc = V3( bo + 72 );
							pos[bone] = b0 + new Vector3( Value( d, vp, 0 ) * sc.X, Value( d, vp, 1 ) * sc.Y, Value( d, vp, 2 ) * sc.Z );
						}
					}
					if ( next <= 0 ) break;
					p += next;
				}
			}

			var world = new float[numBones][];
			var result = new BonePose[numBones];
			for ( var b = 0; b < numBones; b++ )
			{
				var local = FromQuat( Quaternion.Normalize( rot[b] ), pos[b] );
				world[b] = parent[b] >= 0 && parent[b] < b ? Mul( world[parent[b]], local ) : local;
				result[b] = new BonePose { M = Mul( world[b], p2b[b] ) };
			}
			return result;
		}
		catch ( Exception ) { return null; }
	}

	/// <summary>Frame 0 of a compressed animation channel (mstudioanim_valueptr_t), as a raw short.</summary>
	static float Value( byte[] d, int ptr, int axis )
	{
		var off = BitConverter.ToInt16( d, ptr + axis * 2 );
		if ( off <= 0 ) return 0;
		var at = ptr + off;
		return d[at] > 0 ? BitConverter.ToInt16( d, at + 2 ) : 0;
	}

	static string CStr( byte[] d, int at )
	{
		if ( at < 0 || at >= d.Length ) return "";
		var end = Array.IndexOf( d, (byte)0, at );
		return System.Text.Encoding.UTF8.GetString( d, at, (end < 0 ? d.Length : end) - at );
	}
}

sealed record AnimSeq( string Name, float Fps, bool Loop, int Frames, Vector3[][] Pos, Quaternion[][] Rot, bool Moves );
sealed record AnimatedModel( List<(int Bone, string Vmdl)> Parts, int[] Parents, Vector3[] BindPos, Quaternion[] BindRot, List<AnimSeq> Seqs )
{
	/// <summary>By bone, for parts with a cubemap reflection: the part cut up by which way it faces (in the bone's space).</summary>
	public Dictionary<int, List<(Vector3 Facing, string Vmdl)>> Sides { get; init; } = [];
}

/// <summary>A converted model's box and a spread of its vertices, in model space.</summary>
/// <summary>A part of a big model as a model of its own, and the points its triangles use.</summary>
sealed record ModelPiece( string Vmdl, HashSet<(int, int, int)> Points );

sealed record ModelShape( Vector3 Mins, Vector3 Maxs, List<(Vector3 P, Vector3 N)> Vertices )
{
	public Vector3 Center => (Mins + Maxs) / 2;
}

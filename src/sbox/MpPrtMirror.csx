using System;
using System.Collections.Generic;
using Sandbox.Rendering;

/// <summary>Draws the map's real mirrors (func_reflective_glass) as Source does: the scene once more, seen from the other
/// side of the glass, added to its surface. One mirror a frame, as in GMod, and only while it can be seen.</summary>
public sealed class MpPrtMirrors : BasePostProcess
{
	List<MpPrtMirror> mirrors;
	Material material;
	CommandList pass;
	bool failed;
	RealTimeSince seen = 100;
	RealTimeSince resized;
	// the camera on the other side of the mirror, and what it draws into
	CameraComponent other;
	Texture picture;
	bool drawn;
	MpPrtMirror shown;
	MpPrtMirror clipped;

	protected override void OnPreRender()
	{
		shown = null;
		if ( failed || Scene.IsEditor ) return;
		CameraComponent main = Scene.Camera;
		if ( main == null || main == other ) return;
		if ( mirrors == null ) Find();
		MpPrtMirror mirror = failed ? null : InView( main );
		if ( mirror == null )
		{
			if ( other != null && other.IsValid() ) other.Enabled = false;
			if ( clipped != null ) Clip( null );
			return;
		}

		// half the size is plenty behind a normal map
		int width = Math.Max( (int)Screen.Width / 2, 16 ), height = Math.Max( (int)Screen.Height / 2, 16 );
		if ( picture == null || picture.Width == width && picture.Height == height ) resized = 0;
		// a high resolution screenshot changes the size of the screen for one frame: the old picture still fits then
		drawn = picture != null && resized <= 0.5f;
		if ( !drawn )
		{
			if ( picture != null ) picture.Dispose();
			picture = Texture.CreateRenderTarget( "MapPorter mirror", ImageFormat.RGBA16161616F, new Vector2( width, height ) );
		}
		if ( other == null || !other.IsValid() )
		{
			GameObject go = Scene.CreateObject();
			go.Name = "MapPorter mirror";
			go.NetworkMode = NetworkMode.Never;
			other = go.AddComponent<CameraComponent>();
			other.IsMainCamera = false;
			other.EnablePostProcessing = false;
			other.Priority = main.Priority - 1;
		}
		other.RenderTarget = picture;
		other.BackgroundColor = main.BackgroundColor;
		other.ClearFlags = main.ClearFlags;
		other.FieldOfView = main.FieldOfView;
		other.FovAxis = main.FovAxis;
		other.ZNear = main.ZNear;
		other.ZFar = main.ZFar;
		other.RenderExcludeTags = main.RenderExcludeTags;
		Vector3 n = mirror.Normal;
		Rotation look = main.WorldRotation;
		float over = Vector3.Dot( main.WorldPosition - mirror.Position, n );
		other.WorldPosition = main.WorldPosition - n * (2 * over);
		other.WorldRotation = Rotation.LookAt( look.Forward - n * (2 * Vector3.Dot( look.Forward, n )), look.Up - n * (2 * Vector3.Dot( look.Up, n )) );
		other.Enabled = true;
		shown = mirror;
		if ( mirror != clipped ) Clip( mirror );
	}

	// What lies behind the glass would hide the room from a camera down there, so the surfaces' shader leaves it out for
	// every camera behind this plane
	void Clip( MpPrtMirror mirror )
	{
		clipped = mirror;
		Vector4 plane = new Vector4( 0, 0, 0, 0 );
		if ( mirror != null ) plane = new Vector4( mirror.Normal.x, mirror.Normal.y, mirror.Normal.z, Vector3.Dot( mirror.Position, mirror.Normal ) );
		foreach ( MpPrtGmod g in Scene.GetAllComponents<MpPrtGmod>() )
		{
			ModelRenderer r = g.GetComponent<ModelRenderer>();
			if ( r != null ) r.Attributes.Set( "GmodMirror", plane );
		}
	}

	public override void Render()
	{
		if ( shown == null || Camera == other || !drawn ) return;
		if ( pass == null ) pass = new CommandList( "MapPorter mirror" );
		pass.Reset();
		Vector4 fog = new Vector4( 0, 0, 0, 0 );
		// the map's own fog; the volume that makes water murky has one as well
		foreach ( Fog f in Scene.GetAllComponents<Fog>() )
		{
			if ( f.GameObject.GetComponent<MpPrtFog>() == null ) continue;
			fog = new Vector4( f.DistanceRange.x, f.DistanceRange.y, f.MaximumOpacity, 0 );
			break;
		}
		// what its camera sees half a picture to the right and down of its middle
		float across = MathF.Tan( other.FieldOfView * MathF.PI / 360 );
		if ( other.FovAxis == CameraComponent.Axis.Vertical ) across *= (float)picture.Width / picture.Height;
		pass.Attributes.Set( "Mirrored", picture );
		pass.Attributes.Set( "MirrorEye", other.WorldPosition );
		pass.Attributes.Set( "MirrorForward", other.WorldRotation.Forward );
		pass.Attributes.Set( "MirrorRight", other.WorldRotation.Right / across );
		pass.Attributes.Set( "MirrorDown", other.WorldRotation.Down / across * ((float)picture.Width / picture.Height) );
		pass.Attributes.Set( "MirrorBump", shown.Bump );
		pass.Attributes.Set( "MirrorMask", shown.Mask );
		pass.Attributes.Set( "MirrorTint", shown.Tint );
		pass.Attributes.Set( "MirrorAmount", shown.Amount );
		pass.Attributes.Set( "MirrorFresnel", shown.Fresnel );
		pass.Attributes.Set( "MirrorFog", fog );
		pass.Draw( shown.Buffer, material, 0, shown.Vertices.Count );
		InsertCommandList( pass, Stage.AfterOpaque, 0, "MapPorter mirror" );
	}

	void Find()
	{
		mirrors = new List<MpPrtMirror>();
		foreach ( MpPrtGmod g in Scene.GetAllComponents<MpPrtGmod>() )
		{
			MpPrtGmodData data = MpPrtGmodData.Of( g.Folder, g.Stamp );
			if ( data != null ) data.MirrorsOf( g.Mesh, g.WorldTransform, mirrors );
		}
		foreach ( MpPrtMirror m in mirrors )
		{
			m.Buffer = new GpuBuffer<Vertex>( m.Vertices.Count, GpuBuffer.UsageFlags.Vertex );
			m.Buffer.SetData( m.Vertices );
		}
		if ( mirrors.Count == 0 ) return;
		material = Material.FromShader( "shaders/mapporter/mapporter_mirror.shader" );
		if ( material == null || material.IsError ) { failed = true; Log.Warning( "MapPorter: the mirror shader didn't load" ); }
	}

	// The nearest mirror the camera is in front of and can see
	MpPrtMirror InView( CameraComponent camera )
	{
		if ( mirrors.Count == 0 ) return null;
		Vector3 eye = camera.WorldPosition;
		Frustum frustum = camera.GetFrustum();
		MpPrtMirror best = null;
		float nearest = float.MaxValue;
		foreach ( MpPrtMirror m in mirrors )
		{
			if ( Vector3.Dot( eye - m.Position, m.Normal ) <= 1 || !frustum.IsInside( m.Bounds, true ) ) continue;
			float away = m.Bounds.ClosestPoint( eye ).DistanceSquared( eye );
			if ( away < nearest ) { best = m; nearest = away; }
		}
		if ( best == null ) return null;

		// drawing the scene twice is a waste while walls hide the mirror: look for it at a few places, others every frame
		int turn = (int)(RealTime.Now * 60);
		for ( int i = 0; i < 12 && seen > 0; i++ )
		{
			int n = turn * 12 + i;
			Vector3 at = best.Bounds.Mins + best.Bounds.Size * new Vector3( n * 0.7549f % 1, n * 0.5698f % 1, n * 0.6823f % 1 );
			at += best.Normal * (2 - Vector3.Dot( at - best.Position, best.Normal ));
			if ( !Scene.Trace.Ray( eye, at ).WithoutTags( "player" ).Run().Hit ) seen = 0;
		}
		return seen < 1.5f ? best : null;
	}

	protected override void OnDestroy()
	{
		if ( mirrors != null ) foreach ( MpPrtMirror m in mirrors ) if ( m.Buffer != null ) m.Buffer.Dispose();
		mirrors = null;
		pass = null;
		if ( other != null && other.IsValid() ) other.GameObject.Destroy();
		other = null;
		if ( picture != null ) picture.Dispose();
		picture = null;
	}
}

using System;
using System.Collections.Generic;
using Sandbox.Rendering;

/// <summary>Written by MapPorter. One of Source's glows: a glow sprite, a laser, or a point_spotlight's cone with the halo
/// at its lamp. MpPrtGlows draws them all.</summary>
public sealed class MpPrtGlow : Component, Component.ExecuteInEditor
{
	/// <summary>0 a glow sprite, 1 one with a fixed size on the screen, 2 an additive sprite, 3 a laser, 4 a spotlight.</summary>
	[Property] public int Kind { get; set; }
	[Property] public Texture Image { get; set; }
	/// <summary>A spotlight's halo.</summary>
	[Property] public Texture Halo { get; set; }
	/// <summary>What is added to the picture, in gamma space as Source has it.</summary>
	[Property] public Vector3 Tint { get; set; }
	/// <summary>Half the width of a sprite, or of a beam.</summary>
	[Property] public float Size { get; set; } = 32;
	/// <summary>How far around it Source looks to tell how much of a glow is hidden (GlowProxySize).</summary>
	[Property] public float Proxy { get; set; } = 2;
	/// <summary>How fast a laser's texture runs along it (TextureScroll).</summary>
	[Property] public float Scroll { get; set; }
	/// <summary>Where a beam ends, seen from the object.</summary>
	[Property] public Vector3 End { get; set; }

	// changes whenever a glow comes or goes
	static readonly int[] Changes = new int[1];
	public static int Version() { return Changes[0]; }

	protected override void OnEnabled() { Changes[0]++; }
	protected override void OnDisabled() { Changes[0]++; }
}

/// <summary>Draws the map's glows over the finished scene, before the colour correction, as Source does: added in gamma
/// space. Added to the light of the scene instead, as sprites normally are, they all but vanish in front of dark walls.</summary>
public sealed class MpPrtGlows : BasePostProcess
{
	readonly List<MpPrtGlow> glows = new List<MpPrtGlow>();
	readonly List<Transform> places = new List<Transform>();
	// one run of vertices for each texture
	readonly List<Texture> images = new List<Texture>();
	readonly List<int> starts = new List<int>();
	int version = -1;
	GpuBuffer<Vertex> buffer;
	CommandList pass;
	CameraComponent shownBy;
	Material material;
	bool failed;

	public override void Render()
	{
		if ( failed ) return;
		if ( version != MpPrtGlow.Version() )
		{
			version = MpPrtGlow.Version();
			glows.Clear();
			foreach ( MpPrtGlow g in Scene.GetAllComponents<MpPrtGlow>() ) if ( g.Image != null ) glows.Add( g );
			glows.Sort( ( a, b ) => string.CompareOrdinal( a.Image.ResourcePath, b.Image.ResourcePath ) );
			Build();
		}
		else if ( Moved() ) Build();
		if ( buffer == null ) { Hide(); return; }

		Vector4 fog = new Vector4( 0, 0, 0, 0 );
		// the map's own fog; the volume that makes water murky has one as well
		foreach ( Fog f in Scene.GetAllComponents<Fog>() )
		{
			if ( f.GameObject.GetComponent<MpPrtFog>() == null ) continue;
			Vector2 range = f.DistanceRange;
			fog = new Vector4( range.x, range.y, f.MaximumOpacity, 0 );
			break;
		}
		if ( pass == null ) pass = new CommandList( "MapPorter glows" );
		pass.Reset();
		pass.Attributes.GrabDepthTexture( "ViewDepth" );
		pass.Attributes.Set( "GlowFog", fog );
		for ( int i = 0; i < images.Count; i++ )
		{
			int stop = i + 1 < starts.Count ? starts[i + 1] : buffer.ElementCount;
			pass.Attributes.Set( "Glow", images[i] );
			pass.Draw( buffer, material, starts[i], stop - starts[i] );
		}
		// a camera leaves this stage out unless it was given a list for it itself: what a post process inserts doesn't count
		if ( shownBy == Camera ) return;
		Hide();
		shownBy = Camera;
		shownBy.AddCommandList( pass, Stage.EarlyUI );
	}

	void Hide()
	{
		if ( shownBy != null && shownBy.IsValid() && pass != null ) shownBy.RemoveCommandList( pass );
		shownBy = null;
	}

	protected override void OnDisabled() { Hide(); }

	bool Moved()
	{
		for ( int i = 0; i < glows.Count; i++ ) if ( glows[i].WorldTransform != places[i] ) return true;
		return false;
	}

	void Build()
	{
		places.Clear();
		images.Clear();
		starts.Clear();
		if ( buffer != null ) buffer.Dispose();
		buffer = null;
		if ( glows.Count == 0 ) return;
		if ( material == null ) material = Material.FromShader( "shaders/mapporter/mapporter_glow.shader" );
		if ( material == null || material.IsError ) { failed = true; Log.Warning( "MapPorter: the glow shader didn't load" ); return; }

		// the halos after everything else
		List<Vertex> v = new List<Vertex>();
		foreach ( MpPrtGlow g in glows )
		{
			places.Add( g.WorldTransform );
			if ( images.Count == 0 || images[images.Count - 1] != g.Image ) { images.Add( g.Image ); starts.Add( v.Count ); }
			Vector3 end = g.WorldPosition + g.WorldRotation * g.End;
			// a laser's texture repeats every 100 units (DrawSegs), a cone's covers it once
			float wrap = g.Kind == 3 ? g.End.Length / 100 : 1;
			// a cone fades out from 64 / 255 to nothing
			Vector3 tint = g.Kind == 4 ? g.Tint * (64f / 255f) : g.Tint;
			Quad( v, g.WorldPosition, end, tint, g.Size, wrap, g.Kind, g.Proxy, g.Kind == 4 ? 0 : 1, g.Scroll );
		}
		foreach ( MpPrtGlow g in glows )
		{
			if ( g.Kind != 4 || g.Halo == null ) continue;
			if ( images[images.Count - 1] != g.Halo ) { images.Add( g.Halo ); starts.Add( v.Count ); }
			Quad( v, g.WorldPosition, g.WorldPosition + g.WorldRotation * g.End, g.Tint, 60, g.Size, 5, 8, 1, 0 );
		}

		buffer = new GpuBuffer<Vertex>( v.Count, GpuBuffer.UsageFlags.Vertex );
		buffer.SetData( v );
	}

	static void Quad( List<Vertex> v, Vector3 start, Vector3 end, Vector3 tint, float size, float wrap, float kind, float proxy, float atEnd, float scroll )
	{
		for ( int i = 0; i < 6; i++ )
		{
			// corners 0 1 2, 0 2 3
			int c = i < 3 ? i : i == 3 ? 0 : i - 2;
			Vertex x = new Vertex( start );
			x.Normal = tint;
			x.TexCoord0 = new Vector4( c == 1 || c == 2 ? 1 : -1, c > 1 ? 1 : -1, size, wrap );
			x.TexCoord1 = new Vector4( kind, proxy, atEnd, scroll );
			x.Tangent = new Vector4( end.x, end.y, end.z, 0 );
			v.Add( x );
		}
	}

	protected override void OnDestroy()
	{
		Hide();
		if ( buffer != null ) buffer.Dispose();
		buffer = null;
		pass = null;
	}
}

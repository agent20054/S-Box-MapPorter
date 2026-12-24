using System;
using System.Collections.Generic;

/// <summary>Written by MapPorter for maps with NPC nodes. s&box's navigation mesh is made with the map as it starts, so this
/// remakes the part around a door, lift or train once it has moved and stopped, while there are NPCs to use it. NPCs open the
/// doors GMod's NPCs can open (prop_door_rotating, tagged "nonav" so that paths lead through them).</summary>
public class MpPrtNavigation : Component
{
	class Mover
	{
		public GameObject Go;
		public MpPrtDoorRotating Door;
		public Transform Built;
		public BBox BuiltBounds;
		public Transform Last;
	}

	List<Mover> movers;
	float next;

	void Add( Component c )
	{
		Mover m = new Mover();
		m.Go = c.GameObject;
		if ( m.Go.Tags.Has( "nonav" ) ) m.Door = c as MpPrtDoorRotating;
		m.Built = m.Go.WorldTransform;
		m.Last = m.Built;
		m.BuiltBounds = m.Go.GetBounds();
		// a door that starts open was closed when the mesh was made
		MpPrtMover slider = c as MpPrtMover;
		if ( slider != null )
		{
			Vector3 jump = slider.StartJump;
			m.Built = m.Built.WithPosition( m.Built.Position - jump );
			m.BuiltBounds = new BBox( m.BuiltBounds.Mins - jump, m.BuiltBounds.Maxs - jump );
		}
		movers.Add( m );
	}

	protected override void OnUpdate()
	{
		if ( Scene.IsEditor || Time.Now < next ) return;
		next = Time.Now + 0.25f;
		if ( Scene.NavMesh == null || !Scene.NavMesh.IsEnabled ) return;
		if ( movers == null )
		{
			movers = new List<Mover>();
			foreach ( MpPrtMover c in Scene.GetAllComponents<MpPrtMover>() ) Add( c );
			foreach ( MpPrtDoorRotating c in Scene.GetAllComponents<MpPrtDoorRotating>() ) Add( c );
			foreach ( MpPrtTrain c in Scene.GetAllComponents<MpPrtTrain>() ) Add( c );
			return;
		}
		List<NavMeshAgent> agents = new List<NavMeshAgent>();
		foreach ( NavMeshAgent a in Scene.GetAllComponents<NavMeshAgent>() ) agents.Add( a );
		if ( agents.Count == 0 ) return;
		bool asked = false;
		for ( int i = 0; i < movers.Count; i++ )
		{
			Mover m = movers[i];
			if ( m.Go == null || !m.Go.IsValid ) continue;
			if ( m.Door != null ) { OpenFor( m.Door, agents ); continue; }
			Transform now = m.Go.WorldTransform;
			bool resting = Same( now, m.Last );
			m.Last = now;
			// one a turn: each remakes the mesh of a 1024 unit square or more
			if ( asked || !resting || Same( now, m.Built ) ) continue;
			BBox bounds = m.Go.GetBounds();
			Scene.NavMesh.RequestTilesGeneration( m.BuiltBounds.AddBBox( bounds ) );
			m.Built = now;
			m.BuiltBounds = bounds;
			asked = true;
		}
	}

	static bool Same( Transform a, Transform b )
	{
		return a.Position.Distance( b.Position ) < 0.5f && a.Rotation.Distance( b.Rotation ) < 0.5f;
	}

	void OpenFor( MpPrtDoorRotating door, List<NavMeshAgent> agents )
	{
		if ( door.Locked || door.Goal != 0 ) return;
		Vector3 middle = door.GameObject.GetBounds().Center;
		for ( int i = 0; i < agents.Count; i++ )
		{
			if ( !agents[i].TargetPosition.HasValue ) continue;
			Vector3 d = agents[i].WorldPosition - middle;
			if ( Math.Abs( d.z ) > 80 || d.WithZ( 0 ).Length > 72 ) continue;
			door.Open( agents[i].GameObject );
			return;
		}
	}
}

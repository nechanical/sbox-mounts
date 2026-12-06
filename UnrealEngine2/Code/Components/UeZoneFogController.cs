namespace UnrealEngine2;

public sealed class UeFogBspNode
{
	public Vector4 Plane { get; set; }
	public int Back { get; set; }
	public int Front { get; set; }
	public byte BackZone { get; set; }
	public byte FrontZone { get; set; }
}

public sealed class UeFogZone
{
	public string Name { get; set; }
	public int Index { get; set; }
	public bool Enabled { get; set; }
	public bool ClearToFogColor { get; set; }
	public Vector2 Range { get; set; }
	public Color Color { get; set; }
}

[Hide]
public sealed class UeZoneFogController : Component, Component.ExecuteInEditor
{
	[Property] public Fog Fog { get; set; }
	[Property] public List<UeFogBspNode> Nodes { get; set; } = new();
	[Property] public List<UeFogZone> Zones { get; set; } = new();

	CameraComponent _clearColorCamera;
	Color _previousClearColor;
	Color _appliedClearColor;

	/// <summary>Descend the world BSP until a child is absent. Its side's zone is the leaf zone.</summary>
	public int ZoneAt( Vector3 position )
	{
		int nodeIndex = 0;
		for ( int step = 0; step < Nodes.Count && nodeIndex < Nodes.Count; step++ )
		{
			var node = Nodes[nodeIndex];
			var plane = node.Plane;
			bool front = plane.x * position.x + plane.y * position.y + plane.z * position.z >= plane.w;
			nodeIndex = front ? node.Front : node.Back;
			if ( nodeIndex < 0 )
				return front ? node.FrontZone : node.BackZone;
		}
		return 0;
	}

	public void ApplyZoneAt( Vector3 position ) => ApplyZoneAt( position, null );

	void ApplyZoneAt( Vector3 position, CameraComponent camera )
	{
		if ( Fog == null )
		{
			RestoreClearColor();
			return;
		}
		int index = Nodes.Count > 0 ? ZoneAt( position ) : (Zones.FirstOrDefault()?.Index ?? 0);
		var zone = Zones.FirstOrDefault( z => z.Index == index ) ?? Zones.FirstOrDefault( z => z.Index == 0 );
		bool enabled = zone?.Enabled == true;
		if ( Fog.FogEnabled != enabled )
			Fog.FogEnabled = enabled;
		if ( camera != null )
			UpdateClearColor( camera, zone );
		if ( !enabled ) return;
		if ( Fog.DistanceRange != zone.Range ) Fog.DistanceRange = zone.Range;
		if ( Fog.Color != zone.Color ) Fog.Color = zone.Color;
	}

	void UpdateClearColor( CameraComponent camera, UeFogZone zone )
	{
		if ( _clearColorCamera != camera || zone?.ClearToFogColor != true )
			RestoreClearColor();
		if ( zone?.ClearToFogColor != true ) return;

		if ( _clearColorCamera == null || camera.BackgroundColor != _appliedClearColor )
			_previousClearColor = camera.BackgroundColor;
		_clearColorCamera = camera;
		_appliedClearColor = zone.Color;
		if ( camera.BackgroundColor != _appliedClearColor )
			camera.BackgroundColor = _appliedClearColor;
	}

	void RestoreClearColor()
	{
		if ( _clearColorCamera is { } camera && camera.BackgroundColor == _appliedClearColor )
			camera.BackgroundColor = _previousClearColor;
		_clearColorCamera = null;
	}

	void UpdateForCamera()
	{
		var camera = Scene?.Camera;
		if ( camera == null && Scene != null )
			camera = Scene.GetAllComponents<CameraComponent>().FirstOrDefault( c => c.Active );
		if ( camera != null )
			ApplyZoneAt( WorldTransform.PointToLocal( camera.WorldPosition ), camera );
		else
			RestoreClearColor();
	}

	protected override void OnUpdate() => UpdateForCamera();
	protected override void OnPreRender() => UpdateForCamera();
	protected override void OnDisabled() => RestoreClearColor();
	protected override void OnDestroy() => RestoreClearColor();
}

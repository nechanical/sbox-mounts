namespace UnrealEngine2;

/// <summary>
/// Keeps a UE2 SkyZoneInfo 3D skybox anchored to the active camera position so skybox
/// geometry behaves as an infinite rotation-only backdrop with exact skybox-space fog distances.
/// </summary>
[Hide]
public sealed class UeSkyAnchor : Component, Component.ExecuteInEditor
{
	void SyncToCamera()
	{
		var cam = Scene?.Camera;
		if ( cam == null && Scene != null )
			cam = Scene.GetAllComponents<CameraComponent>().FirstOrDefault( c => c.Active );

		if ( cam != null )
			WorldPosition = cam.WorldPosition;
	}

	protected override void OnUpdate() => SyncToCamera();
	protected override void OnPreRender() => SyncToCamera();
}

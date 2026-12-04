namespace UnrealEngine2;

public sealed partial class UeMover
{
	Dictionary<string, SoundEvent> _soundEvents;

	int _currentKey;
	int _targetKey;
	Vector3 _startOffset;
	Angles _startAngles;
	float _progress;
	bool _moving;
	float _returnAt = float.PositiveInfinity;
	SoundHandle _activeSound;

	int KeyCount => KeyPositions == null ? 0 : Math.Clamp( NumKeys > 0 ? Math.Min( NumKeys, KeyPositions.Count ) : KeyPositions.Count, 0, KeyPositions.Count );
	int HomeKey => KeyPositions == null || KeyPositions.Count == 0 ? 0 : Math.Clamp( InitialKey, 0, KeyPositions.Count - 1 );

	protected override void OnStart()
	{
		if ( !AutoDrive ) return;
		_currentKey = HomeKey;
		_targetKey = _currentKey;
		_moving = false;
		_returnAt = float.PositiveInfinity;
		ApplyKeyPose( _currentKey );
	}

	protected override void OnDisabled() => StopActiveSound();
	protected override void OnDestroy() => StopActiveSound();

	public void RestoreInitialState()
	{
		StopActiveSound();
		_moving = false;
		_returnAt = float.PositiveInfinity;
		_currentKey = HomeKey;
		_targetKey = _currentKey;
		ApplyKeyPose( _currentKey );
	}

	public void Trigger()
	{
		int count = KeyCount;
		if ( count <= 1 ) return;

		int home = HomeKey;
		int next;
		if ( _moving )
		{
			next = _targetKey == home ? OpenKey( home, count ) : home;
		}
		else if ( _currentKey == home )
		{
			next = OpenKey( home, count );
		}
		else if ( count > 2 && !IsDoor )
		{
			next = (_currentKey + 1) % count;
		}
		else
		{
			next = home;
		}

		MoveToKey( next );
	}

	public void MoveToKey( int targetKey )
	{
		if ( KeyPositions == null || KeyPositions.Count == 0 ) return;
		targetKey = Math.Clamp( targetKey, 0, KeyPositions.Count - 1 );
		if ( !_moving && _currentKey == targetKey ) return;

		_startOffset = LocalPosition - BasePosition;
		_startAngles = _moving
			? CurrentInterpolatedAngles()
			: KeyAnglesAt( _currentKey );
		_targetKey = targetKey;
		_progress = 0f;
		_moving = true;
		_returnAt = float.PositiveInfinity;

		StopActiveSound();
		bool opening = targetKey != HomeKey;
		_activeSound = PlayMoverSound( opening ? OpeningSound : ClosingSound );

		if ( MoveTime <= 1e-4f )
			Arrive();
	}

	protected override void OnFixedUpdate()
	{
		if ( !AutoDrive || KeyPositions == null || KeyPositions.Count <= 1 ) return;

		if ( !_moving )
		{
			if ( float.IsFinite( _returnAt ) && Time.Now >= _returnAt )
			{
				_returnAt = float.PositiveInfinity;
				MoveToKey( HomeKey );
			}
			return;
		}

		float duration = MathF.Max( 1e-4f, MoveTime );
		_progress = MathF.Min( 1f, _progress + Time.Delta / duration );
		float s = SmoothStep( _progress );

		var targetOffset = KeyPositions[_targetKey];
		var targetAngles = KeyAnglesAt( _targetKey );
		LocalPosition = BasePosition + Vector3.Lerp( _startOffset, targetOffset, s );
		LocalRotation = (BaseAngles + Angles.Lerp( _startAngles, targetAngles, s )).ToRotation();

		if ( _activeSound.IsValid() )
			_activeSound.Position = WorldPosition;

		if ( _progress >= 1f )
			Arrive();
	}

	void Arrive()
	{
		_moving = false;
		_currentKey = _targetKey;
		ApplyKeyPose( _currentKey );
		StopActiveSound();

		bool atHome = _currentKey == HomeKey;
		PlayMoverSound( atHome ? ClosedSound : OpenedSound );

		if ( !atHome && StayOpenTime > 0f )
			_returnAt = Time.Now + StayOpenTime;
	}

	void ApplyKeyPose( int key )
	{
		if ( KeyPositions == null || key < 0 || key >= KeyPositions.Count ) return;
		LocalPosition = BasePosition + KeyPositions[key];
		LocalRotation = (BaseAngles + KeyAnglesAt( key )).ToRotation();
	}

	Angles KeyAnglesAt( int key )
		=> KeyRotations != null && key >= 0 && key < KeyRotations.Count ? KeyRotations[key] : default;

	Angles CurrentInterpolatedAngles()
		=> Angles.Lerp( _startAngles, KeyAnglesAt( _targetKey ), SmoothStep( _progress ) );

	static int OpenKey( int home, int count ) => home == 0 ? 1 : (home + 1) % count;
	static float SmoothStep( float t ) => t * t * (3f - 2f * t);

	SoundHandle PlayMoverSound( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) || !path.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase ) )
			return null;

		_soundEvents ??= new Dictionary<string, SoundEvent>( 4, StringComparer.OrdinalIgnoreCase );
		if ( !_soundEvents.TryGetValue( path, out var evt ) )
		{
			var file = SoundFile.Load( path );
			evt = file != null && !file.IsError
				? new SoundEvent { Sounds = [file], DistanceAttenuation = true, Distance = 1024f }
				: null;
			_soundEvents[path] = evt;
		}
		return evt != null ? Sound.Play( evt, WorldPosition ) : null;
	}

	void StopActiveSound()
	{
		if ( _activeSound.IsValid() ) _activeSound.Stop();
		_activeSound = null;
	}

	bool Component.IPressable.CanPress( Component.IPressable.Event e )
		=> AutoDrive && !StartSealed && KeyCount > 1;

	bool Component.IPressable.Press( Component.IPressable.Event e )
	{
		if ( !AutoDrive || StartSealed || KeyCount <= 1 ) return false;
		Trigger();
		return true;
	}
}

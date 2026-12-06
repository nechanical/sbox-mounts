using System.Collections.Concurrent;
using UnrealEngine2.Unreal;

namespace UnrealEngine2;

/// <summary>
/// Base mount for Unreal Engine 2 / 2.5 games (.utx, .uax, .usx, .ukx, .u, .rom, .ogg).
/// Indexes package headers at mount time and reads export byte ranges on demand so large packages
/// are never pinned in memory.
/// </summary>
public abstract class UnrealEngine2Mount : BaseGameMount
{
	protected abstract long AppId { get; }
	protected internal abstract string MapExtension { get; }

	UnrealActorTable _actors;
	internal UnrealActorTable Actors => _actors ??= CreateActorTable();

	/// <summary>
	/// The placed actor classes this game's maps import. A game adds its own classes to the stock Engine ones.
	/// </summary>
	protected virtual UnrealActorTable CreateActorTable() => UnrealActorTable.CreateStock();

	/// <summary>
	/// The animation set the game's script links to a mesh with LinkSkelAnim, as "Package.Animation".
	/// </summary>
	protected virtual string GetLinkedAnimation( UnrealPackage pkg, UnrealExport mesh ) => null;

	/// <summary>
	/// Further animation sets the game plays on a mesh. Each is imported only when its rig matches the mesh.
	/// </summary>
	protected virtual IEnumerable<string> GetCompanionAnimations( UnrealPackage pkg, UnrealExport mesh, UnrealObjectRef defaultAnimation ) => [];

	public override long? SteamAppId => AppId;

	BaseFileSystem _fileSystem;
	protected IReadOnlyList<string> IndexedPaths( string name ) => _packageFiles.TryGetValue( name, out var paths ) ? paths : [];
	protected UnrealPackage ReadDependencyHeader( string path ) => ReadPackageHeader( path, Path.GetFileNameWithoutExtension( path ) );
	protected IEnumerable<string> ScriptRegistries => _fileSystem.DirectoryExists( "System" )
		? _fileSystem.FindFile( "System", "*.ucl", false ).Select( file => "System/" + Path.GetFileName( file ) ) : [];
	protected IEnumerable<string> ScriptConfigFiles => _fileSystem.DirectoryExists( "System" )
		? _fileSystem.FindFile( "System", "*.ini", false ).Select( file => "System/" + Path.GetFileName( file ) ) : [];
	protected IEnumerable<string> ScriptPackagePaths => _packageFiles.Values.SelectMany( paths => paths )
		.Where( path => path.EndsWith( ".u", StringComparison.OrdinalIgnoreCase ) );

	// PackageName (case-insensitive) -> relative file path(s) in _fileSystem
	readonly Dictionary<string, List<string>> _packageFiles = new( StringComparer.OrdinalIgnoreCase );
	// Header-only package metadata cache (deduplicates concurrent loads)
	readonly object _packageLock = new();
	readonly Dictionary<string, UnrealPackage> _packageHeaders = new( StringComparer.OrdinalIgnoreCase );

	readonly ConcurrentDictionary<UColor, Texture> _constantTextures = new();
	readonly ConcurrentDictionary<string, ResourceBuild<Texture>> _textureCache = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, ResourceBuild<Material>> _materialCache = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, ResourceBuild<MaterialPasses>> _materialPassesCache = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, ResourceBuild<SoundFile>> _soundCache = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, (UnrealPackage Package, UnrealLevelData Level)> _pendingSkyboxLevels = new( StringComparer.OrdinalIgnoreCase );
	Material _fallbackMaterial;

	// Runtime lookup for map-embedded procedural textures (e.g. CandleFlame inside a .rom)
	readonly Dictionary<string, Texture> _ownedTextures = new( StringComparer.OrdinalIgnoreCase );
	readonly object _textureAliasLock = new();
	int _textureAliasGeneration;
	bool _textureAliasesActive;
	static readonly ConcurrentDictionary<string, Texture> _namedTextures = new( StringComparer.OrdinalIgnoreCase );
	public static Texture FindNamedTexture( string name )
		=> !string.IsNullOrEmpty( name ) && _namedTextures.TryGetValue( name, out var tex ) ? tex : null;
	readonly ConcurrentDictionary<string, ResourceBuild<UnrealObjectRef[]>> _soundGroups = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, List<(SoundFile Sample, double Weight)>> _loopingSoundChoices = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, (float W, float H)> _textureSizeCache = new( StringComparer.OrdinalIgnoreCase );

	// Registered virtual paths for canonical resource loading & cross-referencing
	readonly ResourcePaths _textureMountPaths = new();
	readonly ResourcePaths _materialMountPaths = new();
	readonly ResourcePaths _staticMeshMountPaths = new();
	readonly ResourcePaths _skeletalMeshMountPaths = new();
	readonly Dictionary<string, UnrealObjectRef> _animations = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<UnrealExport, (string[] Names, int[] Parents)> _animationSkeletons = new();
	// Many meshes share one MeshAnimation. Weak references let consecutive model loads reuse the parsed tracks
	// without keeping tens of megabytes alive once those models are built.
	readonly ConcurrentDictionary<UnrealExport, WeakReference<UnrealMeshAnimationData>> _animationData = new();
	readonly ResourcePaths _soundMountPaths = new();
	readonly ResourcePaths _loopSoundMountPaths = new();

	protected override void Initialize( InitializeContext context )
	{
		if ( !context.IsAppInstalled( AppId ) )
			return;

		_fileSystem = context.GetFileSystem( AppId );
		IsInstalled = _fileSystem is not null;
	}

	protected override void Shutdown()
	{
		lock ( _packageLock )
			_packageHeaders.Clear();
		lock ( _textureAliasLock )
		{
			_textureAliasesActive = false;
			_textureAliasGeneration++;
			foreach ( var alias in _ownedTextures ) _namedTextures.TryRemove( alias );
			_ownedTextures.Clear();
		}
		_textureCache.Clear();
		_constantTextures.Clear();
		_materialCache.Clear();
		_materialPassesCache.Clear();
		_soundCache.Clear();
		_pendingSkyboxLevels.Clear();
		_fallbackMaterial = null;
		_soundGroups.Clear();
		_loopingSoundChoices.Clear();
		_textureSizeCache.Clear();
		_packageFiles.Clear();
		_textureMountPaths.Clear();
		_materialMountPaths.Clear();
		_staticMeshMountPaths.Clear();
		_skeletalMeshMountPaths.Clear();
		_animations.Clear();
		_animationSkeletons.Clear();
		_animationData.Clear();
		_soundMountPaths.Clear();
		_loopSoundMountPaths.Clear();
		base.Shutdown();
	}

	protected override Task Mount( MountContext context )
	{
		if ( _fileSystem is null )
			return Task.CompletedTask;

		IndexPackageDirectory( "Textures", "*.utx" );
		IndexPackageDirectory( "Sounds", "*.uax" );
		IndexPackageDirectory( "StaticMeshes", "*.usx" );
		IndexPackageDirectory( "Animations", "*.ukx" );
		IndexPackageDirectory( "System", "*.u" );
		IndexPackageDirectory( "Maps", $"*{MapExtension}" );

		var registered = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		// 1. Textures & Materials (.utx)
		foreach ( var (relPath, pkg) in EnumeratePackages( "Textures", "*.utx" ) )
		{
			foreach ( var exp in pkg.Exports )
			{
				if ( exp.SerialSize <= 0 ) continue;

				RegisterMaterialExport( context, registered, relPath, pkg, exp );
			}
		}

		// 2. Sounds (.uax) + hidden looping variants for AmbientSound
		foreach ( var (relPath, pkg) in EnumeratePackages( "Sounds", "*.uax" ) )
		{
			foreach ( var exp in pkg.Exports )
			{
				if ( exp.SerialSize <= 0 ) continue;
				if ( !IsSoundExportClass( exp.ClassName ) ) continue;

				RegisterSounds( context, registered, relPath, pkg, exp, embedded: false );
			}
		}

		// 3. Music (.ogg)
		if ( _fileSystem.DirectoryExists( "Music" ) )
		{
			foreach ( var file in _fileSystem.FindFile( "Music", "*.ogg", true ) )
			{
				string relPath = $"Music/{file}".Replace( '\\', '/' );
				string vPath = $"music/{file}".Replace( '\\', '/' ).ToLowerInvariant();
				if ( registered.Add( vPath ) )
					context.Add( ResourceType.Sound, vPath, new OggSoundLoader( relPath ) );
			}
		}

		// 4. Static Meshes (.usx)
		foreach ( var (relPath, pkg) in EnumeratePackages( "StaticMeshes", "*.usx" ) )
		{
			foreach ( var exp in pkg.Exports )
			{
				if ( exp.SerialSize <= 0 ) continue;
				if ( !exp.ClassName.Equals( "StaticMesh", StringComparison.OrdinalIgnoreCase ) ) continue;

				RegisterStaticMesh( context, registered, relPath, pkg, exp );
			}
		}

		// 5. Skeletal Meshes (.ukx)
		foreach ( var (relPath, pkg) in EnumeratePackages( "Animations", "*.ukx" ) )
		{
			foreach ( var exp in pkg.Exports )
			{
				if ( exp.SerialSize <= 0 ) continue;
				RegisterSkeletalExport( context, registered, relPath, pkg, exp );
			}
		}

		// 6. Embedded assets use the same paths after the primary packages claim their exports.
		foreach ( var (relPath, pkg) in EnumeratePackages( "Animations", "*.ukx" )
			.Concat( EnumeratePackages( "StaticMeshes", "*.usx" ) )
			.Concat( EnumeratePackages( "System", "*.u" ) ) )
		{
			bool script = relPath.EndsWith( ".u", StringComparison.OrdinalIgnoreCase );
			bool staticMeshes = relPath.EndsWith( ".usx", StringComparison.OrdinalIgnoreCase );
			foreach ( var exp in pkg.Exports )
			{
				if ( exp.SerialSize <= 0 ) continue;
				if ( IsSoundExportClass( exp.ClassName ) )
					RegisterSounds( context, registered, relPath, pkg, exp, embedded: false );
				else if ( !staticMeshes && exp.ClassName.Equals( "StaticMesh", StringComparison.OrdinalIgnoreCase ) )
					RegisterStaticMesh( context, registered, relPath, pkg, exp );
				else
					RegisterMaterialExport( context, registered, relPath, pkg, exp );
				if ( script ) RegisterSkeletalExport( context, registered, relPath, pkg, exp );
			}
		}

		// 7. Maps (.rom) + hidden 3D skybox companion scenes + embedded map sounds
		// Read each map's uncached header once at mount to capture its LevelSummary Title and embedded sounds.
		var mapTitles = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (relPath, pkg) in EnumeratePackages( "Maps", $"*{MapExtension}", cacheHeaders: false ) )
		{
			var title = UnrealLevel.ReadMapTitle( pkg );
			if ( !string.IsNullOrWhiteSpace( title ) )
				mapTitles[relPath] = title;

			foreach ( var exp in pkg.Exports )
				if ( IsSoundExportClass( exp.ClassName ) && exp.SerialSize > 0 )
					RegisterSounds( context, registered, relPath, pkg, exp, embedded: true );
		}

		if ( _fileSystem.DirectoryExists( "Maps" ) )
		{
			foreach ( var file in _fileSystem.FindFile( "Maps", $"*{MapExtension}", false ) )
			{
				string relPath = $"Maps/{file}".Replace( '\\', '/' );
				string mapName = Path.GetFileNameWithoutExtension( file );
				string vPath = $"maps/{file}".Replace( '\\', '/' ).ToLowerInvariant();
				if ( registered.Add( vPath ) )
					context.Add( ResourceType.Scene, vPath, new MapLoader( relPath, mapName, skybox: false, title: mapTitles.GetValueOrDefault( relPath ) ) );

				string skyPath = $"maps/{mapName}_skybox{MapExtension}".Replace( '\\', '/' ).ToLowerInvariant();
				if ( registered.Add( skyPath ) )
					context.Add( ResourceType.Scene, skyPath, new MapLoader( relPath, mapName, skybox: true ) );
			}
		}


		OnPackagesIndexed();
		lock ( _textureAliasLock ) _textureAliasesActive = true;
		IsMounted = true;
		return Task.CompletedTask;
	}

	protected virtual void OnPackagesIndexed() { }

	void RegisterSkeletalExport( MountContext context, HashSet<string> registered, string relPath, UnrealPackage pkg, UnrealExport exp )
	{
		if ( exp.ClassName.Equals( "MeshAnimation", StringComparison.OrdinalIgnoreCase ) )
		{
			_animations.TryAdd( $"{pkg.PackageName}.{exp.FullName}", pkg.ResolveRef( exp.Index + 1 ) );
			return;
		}
		if ( !exp.ClassName.Equals( "SkeletalMesh", StringComparison.OrdinalIgnoreCase ) ) return;

		string path = MakeResourcePath( "models/skeletal", pkg.PackageName, exp.FullName, ".ukx" );
		if ( !registered.Add( path ) ) return;
		context.Add( ResourceType.Model, path, new SkeletalMeshLoader( relPath, pkg.PackageName, exp.FullName ) );
		_skeletalMeshMountPaths.Add( pkg, exp, path );
	}

	void RegisterMaterialExport( MountContext context, HashSet<string> registered, string relPath, UnrealPackage pkg, UnrealExport exp )
	{
		if ( IsTextureClass( exp.ClassName ) )
		{
			string vPath = MakeResourcePath( "textures", pkg.PackageName, exp.FullName, ".utx" );
			if ( registered.Add( vPath ) )
			{
				context.Add( ResourceType.Texture, vPath, new TextureLoader( relPath, pkg.PackageName, exp.FullName ) );
				_textureMountPaths.Add( pkg, exp, vPath );
			}

			string mPath = MakeResourcePath( "materials", pkg.PackageName, exp.FullName, ".umat" );
			if ( registered.Add( mPath ) )
			{
				context.Add( ResourceType.Material, mPath, new MaterialLoader( relPath, pkg.PackageName, exp.FullName ) );
				_materialMountPaths.Add( pkg, exp, mPath );
			}
		}
		else if ( IsMaterialClass( exp.ClassName ) )
		{
			string mPath = MakeResourcePath( "materials", pkg.PackageName, exp.FullName, ".umat" );
			if ( registered.Add( mPath ) )
			{
				context.Add( ResourceType.Material, mPath, new MaterialLoader( relPath, pkg.PackageName, exp.FullName ) );
				_materialMountPaths.Add( pkg, exp, mPath );
			}
		}
	}

	void RegisterStaticMesh( MountContext context, HashSet<string> registered, string relPath, UnrealPackage pkg, UnrealExport exp )
	{
		string vPath = MakeResourcePath( "models/static", pkg.PackageName, exp.FullName, ".usx" );
		if ( registered.Add( vPath ) )
		{
			context.Add( ResourceType.Model, vPath, new StaticMeshLoader( relPath, pkg.PackageName, exp.FullName ) );
			_staticMeshMountPaths.Add( pkg, exp, vPath );
		}
	}

	void RegisterSounds( MountContext context, HashSet<string> registered, string relPath, UnrealPackage pkg, UnrealExport exp, bool embedded )
	{
		for ( int i = 0; i < 2; i++ )
		{
			bool loop = i == 1;
			string path = SoundPath( pkg, exp, embedded, loop );
			if ( !registered.Add( path ) ) continue;
			context.Add( ResourceType.Sound, path, new PackageSoundLoader( relPath, pkg.PackageName, exp.FullName, loop ) );
			if ( !embedded ) (loop ? _loopSoundMountPaths : _soundMountPaths).Add( pkg, exp, path );
		}
	}

	internal UnrealPackage IndexedPackage( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		var name = Path.GetFileNameWithoutExtension( path );
		return _packageFiles.TryGetValue( name, out var paths ) && paths.Contains( path, StringComparer.OrdinalIgnoreCase )
			? LoadPackageByPath( path, name ) : null;
	}

	void IndexPackageDirectory( string directory, string pattern )
	{
		if ( !_fileSystem.DirectoryExists( directory ) )
			return;

		foreach ( var file in _fileSystem.FindFile( directory, pattern, false ) )
		{
			string relPath = $"{directory}/{file}".Replace( '\\', '/' );
			string pkgName = Path.GetFileNameWithoutExtension( file );

			if ( !_packageFiles.TryGetValue( pkgName, out var list ) )
				_packageFiles[pkgName] = list = new List<string>( 1 );

			list.Add( relPath );
		}
	}

	IEnumerable<(string RelPath, UnrealPackage Package)> EnumeratePackages( string directory, string pattern, bool cacheHeaders = true )
	{
		if ( !_fileSystem.DirectoryExists( directory ) )
			yield break;

		foreach ( var file in _fileSystem.FindFile( directory, pattern, false ) )
		{
			string relPath = $"{directory}/{file}".Replace( '\\', '/' );
			string pkgName = Path.GetFileNameWithoutExtension( file );

			UnrealPackage pkg = null;
			try
			{
				pkg = cacheHeaders ? LoadPackageByPath( relPath, pkgName ) : ReadPackageHeader( relPath, pkgName );
			}
			catch ( Exception ex )
			{
				// An unreadable or non-UE2 file must not stop the rest of the game from mounting.
				Log.Warning( $"Skipping {relPath}: {ex.Message}" );
			}

			if ( pkg != null )
				yield return (relPath, pkg);
		}
	}

	public byte[] ReadFileBytes( string relPath ) => ReadFileBytes( relPath, 512 * 1024 * 1024 );

	protected byte[] ReadFileBytes( string relPath, int maxBytes )
	{
		using var stream = _fileSystem.OpenRead( relPath );
		long length = stream.Length;
		if ( length > maxBytes ) throw new InvalidDataException( $"{relPath} exceeds {maxBytes} bytes." );
		var bytes = new byte[(int)length];
		stream.ReadExactly( bytes );
		return bytes;
	}

	byte[] ReadFileRange( string relPath, int offset, int length )
	{
		using var stream = _fileSystem.OpenRead( relPath );
		if ( length > UnrealReader.MaxBulkBytes ) throw new InvalidDataException( $"Export in {relPath} exceeds {UnrealReader.MaxBulkBytes} bytes." );
		if ( offset < 0 || length < 0 || length > stream.Length - offset )
			throw new EndOfStreamException( $"Range [{offset}..{(long)offset + length}) exceeds {relPath} (length={stream.Length})." );
		stream.Position = offset;
		var bytes = new byte[length];
		stream.ReadExactly( bytes );
		return bytes;
	}

	/// <summary>
	/// Returns the cached header-only UnrealPackage backed by on-demand export range reads.
	/// Deduplicates concurrent loads per package path.
	/// </summary>
	public UnrealPackage LoadPackageByPath( string relPath, string packageName )
	{
		lock ( _packageLock )
		{
			if ( _packageHeaders.TryGetValue( relPath, out var existing ) )
				return existing;

			var pkg = ReadPackageHeader( relPath, packageName );
			_packageHeaders[relPath] = pkg;
			return pkg;
		}
	}

	internal void ReleaseMapResources( string mapRelPath )
	{
		if ( string.IsNullOrEmpty( mapRelPath ) ) return;

		string keyPrefix = mapRelPath + "|";
		string texAliasPrefix = $"ue2tex/{Ident}/{mapRelPath}/".ToLowerInvariant();
		string cubeAliasPrefix = $"ue2cube/{Ident}/{mapRelPath}/".ToLowerInvariant();

		static void RemoveByPrefix<T>( ConcurrentDictionary<string, T> cache, string prefix )
		{
			foreach ( var key in cache.Keys )
			{
				if ( key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) )
					cache.TryRemove( key, out _ );
			}
		}

		RemoveByPrefix( _textureCache, keyPrefix );
		RemoveByPrefix( _textureCache, cubeAliasPrefix );
		RemoveByPrefix( _materialCache, keyPrefix );
		RemoveByPrefix( _materialPassesCache, keyPrefix );
		RemoveByPrefix( _soundCache, keyPrefix );
		RemoveByPrefix( _soundGroups, keyPrefix );
		RemoveByPrefix( _loopingSoundChoices, keyPrefix );
		RemoveByPrefix( _textureSizeCache, keyPrefix );

		lock ( _textureAliasLock )
		{
			List<string> toRemove = null;
			foreach ( var entry in _ownedTextures )
			{
				if ( entry.Key.StartsWith( texAliasPrefix, StringComparison.OrdinalIgnoreCase )
					|| entry.Key.StartsWith( cubeAliasPrefix, StringComparison.OrdinalIgnoreCase ) )
				{
					_namedTextures.TryRemove( entry );
					toRemove ??= new List<string>();
					toRemove.Add( entry.Key );
				}
			}
			if ( toRemove != null )
				foreach ( var k in toRemove ) _ownedTextures.Remove( k );
		}
	}

	/// <summary>Loads a package into memory for a traversal without adding it to the header cache.</summary>
	public UnrealPackage LoadPackageFull( string relPath, string packageName )
		=> UnrealPackage.Read( packageName, ReadFileBytes( relPath ), relPath );

	/// <summary>Reads a package header with on-demand export range reads without caching it for the session.</summary>
	internal UnrealPackage ReadPackageHeaderUncached( string relPath, string packageName )
		=> ReadPackageHeader( relPath, packageName );

	internal void SetPendingSkyboxLevel( string mapName, UnrealPackage pkg, UnrealLevelData level )
		=> _pendingSkyboxLevels[mapName] = (pkg, level);

	internal void ClearPendingSkyboxLevel( string mapName )
		=> _pendingSkyboxLevels.TryRemove( mapName, out _ );

	internal bool TryTakePendingSkyboxLevel( string mapName, out UnrealPackage pkg, out UnrealLevelData level )
	{
		if ( _pendingSkyboxLevels.TryGetValue( mapName, out var cached ) )
		{
			pkg = cached.Package;
			level = cached.Level;
			return true;
		}
		pkg = null;
		level = null;
		return false;
	}

	internal Material GetFallbackMaterial()
	{
		ThreadSafe.AssertIsMainThread();
		if ( _fallbackMaterial != null && !_fallbackMaterial.IsError )
			return _fallbackMaterial;
		_fallbackMaterial = Material.Create( $"ue2_fallback/{Ident}", "shaders/ue2.shader" );
		return _fallbackMaterial;
	}

	UnrealPackage ReadPackageHeader( string relPath, string packageName )
	{
		using var stream = _fileSystem.OpenRead( relPath );
		return UnrealPackage.ReadHeaderOnly( packageName, stream, relPath, ( off, len ) => ReadFileRange( relPath, off, len ) );
	}

	public bool TryResolveObject(
		UnrealPackage contextPkg,
		UnrealObjectRef objRef,
		string preferredExt,
		out UnrealPackage targetPkg,
		out UnrealExport targetExport,
		string expectedClass = null,
		Func<string, bool> classPredicate = null )
	{
		targetPkg = null;
		targetExport = null;

		if ( objRef.IsNull )
			return false;

		bool ClassOk( string cls )
		{
			if ( expectedClass != null && !string.Equals( cls, expectedClass, StringComparison.OrdinalIgnoreCase ) )
				return false;
			if ( classPredicate != null && !classPredicate( cls ) )
				return false;
			return true;
		}

		// A resolved export carries its owner even when a caller prefers the registered mount path.
		if ( objRef.LocalExport != null && (objRef.IsLocal || objRef.OwnerPackage != null) )
		{
			var owner = objRef.OwnerPackage ?? contextPkg;
			if ( owner != null && ClassOk( objRef.LocalExport.ClassName ) )
			{
				targetPkg = owner;
				targetExport = objRef.LocalExport;
				return true;
			}
		}

		// External package lookup: try preferred extension first, then any sibling package with the same name
		if ( _packageFiles.TryGetValue( objRef.PackageName, out var candidates ) )
		{
			foreach ( var p in candidates.OrderByDescending( c => preferredExt != null && c.EndsWith( preferredExt, StringComparison.OrdinalIgnoreCase ) ) )
			{
				try
				{
					var pkg = LoadPackageByPath( p, objRef.PackageName );
					var exp = pkg.FindExport( objRef.ObjectPath, expectedClass, classPredicate );
					if ( exp != null )
					{
						targetPkg = pkg;
						targetExport = exp;
						return true;
					}
				}
				catch ( Exception ex )
				{
					Log.Warning( $"Failed resolving {objRef.PackageName}.{objRef.ObjectPath} in {p}: {ex.Message}" );
				}
			}
		}

		// Fallback: context package only when the reference belongs to it (never hijack missing foreign imports)
		if ( contextPkg != null
			&& (string.IsNullOrEmpty( objRef.PackageName )
				|| string.Equals( objRef.PackageName, contextPkg.PackageName, StringComparison.OrdinalIgnoreCase )) )
		{
			var local = contextPkg.FindExport( objRef.ObjectPath, expectedClass, classPredicate );
			if ( local != null )
			{
				targetPkg = contextPkg;
				targetExport = local;
				return true;
			}
		}

		return false;
	}

	// Material.Create, Material.Load and Model.Load assert the main thread, so every engine entry point that reaches a
	// build is already on it. A worker must not wait here for the main thread: it would wait holding its loader's
	// lock, which the main thread may itself be waiting for.
	sealed class ResourceBuild<T>( Func<T> build ) where T : class
	{
		Func<T> pending = build;
		T value;
		public bool Completed { get; private set; }

		public T Get()
		{
			ThreadSafe.AssertIsMainThread();
			if ( Completed ) return value;

			var create = pending;
			if ( create == null )
			{
				// Recursive lookup from inside this build.
				_recursiveLookups++;
				return null;
			}
			pending = null;
			value = create();
			Completed = true;
			return value;
		}
	}

	static int _recursiveLookups;

	// keepMissing remembers that an object cannot be built, for results that depend only on the package data.
	// A build that threw, or that came up empty while a recursive lookup was cut short, is always retried.
	static T GetOrBuild<T>( ConcurrentDictionary<string, ResourceBuild<T>> cache, string key, Func<T> build, bool keepMissing = false ) where T : class
	{
		var entry = cache.GetOrAdd( key, _ => new ResourceBuild<T>( build ) );
		int recursiveLookups = _recursiveLookups;
		try
		{
			var value = entry.Get();
			if ( value != null || !entry.Completed ) return value;
		}
		catch
		{
			cache.TryRemove( new KeyValuePair<string, ResourceBuild<T>>( key, entry ) );
			throw;
		}
		if ( !keepMissing || recursiveLookups != _recursiveLookups )
			cache.TryRemove( new KeyValuePair<string, ResourceBuild<T>>( key, entry ) );
		return null;
	}

	static string ResourceKey( UnrealPackage pkg, UnrealExport exp ) => $"{pkg.RelativePath ?? pkg.PackageName}|{exp.FullName}";

	// Map sounds remain in a separate namespace from package sounds.
	static bool IsRegisteredPackage( UnrealPackage pkg, string directory, string extension )
		=> string.Equals( pkg.RelativePath, $"{directory}/{pkg.PackageName}{extension}", StringComparison.OrdinalIgnoreCase );

	internal Texture GetConstantTexture( UColor color ) => _constantTextures.GetOrAdd( color, c =>
		Texture.Create( 1, 1, ImageFormat.RGBA8888 ).WithStaticUsage()
			.WithData( new byte[] { c.R, c.G, c.B, c.A } ).Finish() );

	Texture GetOrBuildNamedTexture( string resourceKey, string alias, Func<Texture> build, bool loadMounted = false )
	{
		int generation;
		lock ( _textureAliasLock ) generation = _textureAliasGeneration;
		return GetOrBuild( _textureCache, resourceKey, () =>
		{
			if ( loadMounted && Texture.Load( alias, false ) is { IsError: false } mounted ) return mounted;
			var texture = build();
			if ( texture == null ) return null;
			lock ( _textureAliasLock )
			{
				if ( _textureAliasesActive && generation == _textureAliasGeneration )
					_namedTextures[alias] = _ownedTextures[alias] = texture;
			}
			return texture;
		}, keepMissing: true );
	}

	public Texture GetOrCreateTexture( UnrealPackage contextPkg, UnrealObjectRef texRef )
		=> GetOrCreateTexture( contextPkg, texRef, out _ );

	public Texture GetOrCreateTexture( UnrealPackage contextPkg, UnrealObjectRef texRef, out string textureKey )
	{
		textureKey = null;
		if ( !TryResolveObject( contextPkg, texRef, ".utx", out var pkg, out var exp, classPredicate: IsTextureClass ) )
			return null;

		string keyOut = $"ue2tex/{Ident}/{pkg.RelativePath ?? pkg.PackageName}/{exp.FullName}".ToLowerInvariant();
		if ( _textureMountPaths.TryGetRegistered( pkg, exp, out var path ) )
			keyOut = $"mount://{Ident}/{path}.vtex";
		textureKey = keyOut;

		return GetOrBuildNamedTexture( ResourceKey( pkg, exp ), keyOut, () => TextureLoader.BuildTexture( this, pkg, exp, keyOut ),
			loadMounted: keyOut.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase ) );
	}

	internal Texture GetOrCreateCubemap( UnrealPackage pkg, UnrealExport exp, Func<string, Texture> build )
	{
		var key = $"ue2cube/{Ident}/{pkg.RelativePath ?? pkg.PackageName}/{exp.FullName}".ToLowerInvariant();
		return GetOrBuildNamedTexture( key, key, () => build( key ) );
	}

	public (float W, float H) GetTextureDimensions( UnrealPackage contextPkg, UnrealObjectRef matRef )
	{
		if ( matRef.IsNull ) return (256f, 256f);

		var owner = matRef.OwnerPackage ?? contextPkg;
		string key = $"{owner?.RelativePath ?? matRef.PackageName}|{matRef.PackageName}.{matRef.ObjectPath}";
		if ( _textureSizeCache.TryGetValue( key, out var cached ) )
			return cached;

		(float W, float H) dims;
		try
		{
			dims = ResolveTextureSize( owner, matRef, 0 );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Failed reading texture dimensions for {matRef.PackageName}.{matRef.ObjectPath}: {ex.Message}" );
			dims = (256f, 256f);
		}
		_textureSizeCache[key] = dims;
		return dims;
	}

	(float W, float H) ResolveTextureSize( UnrealPackage contextPkg, UnrealObjectRef nodeRef, int depth )
	{
		if ( nodeRef.IsNull || depth > 8 )
			return (256f, 256f);

		var owner = nodeRef.OwnerPackage ?? contextPkg;
		if ( !TryResolveObject( owner, nodeRef, ".utx", out var pkg, out var exp, classPredicate: IsMaterialOrTextureClass ) )
			return (256f, 256f);

		if ( IsTextureClass( exp.ClassName ) )
		{
			var hdr = UnrealTexture.ReadTextureHeader( pkg, exp );
			if ( hdr.Width > 0 && hdr.Height > 0 )
				return (hdr.Width, hdr.Height);
			if ( exp.ClassName.Equals( "Texture", StringComparison.OrdinalIgnoreCase ) )
				return (hdr.Width > 0 ? hdr.Width : 256f, hdr.Height > 0 ? hdr.Height : 256f);
		}

		var info = UnrealTexture.ReadMaterial( pkg, exp );
		if ( !info.DiffuseRef.IsNull )
			return ResolveTextureSize( pkg, info.DiffuseRef, depth + 1 );
		if ( !info.SecondaryRef.IsNull )
			return ResolveTextureSize( pkg, info.SecondaryRef, depth + 1 );
		if ( !info.FallbackRef.IsNull )
			return ResolveTextureSize( pkg, info.FallbackRef, depth + 1 );

		return (256f, 256f);
	}

	public Material GetOrCreateMaterial( UnrealPackage contextPkg, UnrealObjectRef matRef, MaterialOverrides overrides = default )
	{
		if ( !TryResolveObject( contextPkg, matRef, ".utx", out var pkg, out var exp, classPredicate: IsMaterialOrTextureClass ) )
			return null;

		overrides = overrides.Quantized;
		string variant = overrides.Variant;
		return GetOrBuild( _materialCache, $"{ResourceKey( pkg, exp )}|{variant}", () =>
		{
			var material = pkg.ResolveRef( exp.Index + 1 );
			if ( overrides.IsDefault && _materialMountPaths.TryGetRegistered( pkg, exp, out var path ) )
			{
				var loaded = Material.Load( $"mount://{Ident}/{path}.vmat" );
				if ( loaded is { IsError: false } ) return loaded;
			}
			string name = $"ue2mat/{pkg.RelativePath ?? pkg.PackageName}/{exp.FullName}/{variant}".ToLowerInvariant();
			return MaterialLoader.BuildMaterial( this, pkg, material, name, overrides );
		} );
	}

	public MaterialPasses GetOrCreateMaterialPasses( UnrealPackage contextPkg, UnrealObjectRef matRef, MaterialOverrides overrides = default )
	{
		if ( !TryResolveObject( contextPkg, matRef, ".utx", out var pkg, out var exp, classPredicate: IsMaterialOrTextureClass ) )
			return null;

		overrides = overrides.Quantized;
		string variant = overrides.Variant;
		return GetOrBuild( _materialPassesCache, $"{ResourceKey( pkg, exp )}|{variant}", () =>
		{
			var material = pkg.ResolveRef( exp.Index + 1 );
			if ( !MaterialLoader.NeedsZWriteSplit( this, pkg, material, overrides.Translucent, overrides.Modulated ) )
			{
				var single = GetOrCreateMaterial( pkg, material, overrides );
				return single != null ? new MaterialPasses( single ) : null;
			}
			string name = $"ue2mat/{pkg.RelativePath ?? pkg.PackageName}/{exp.FullName}/{variant}".ToLowerInvariant();
			return MaterialLoader.BuildMaterialPasses( this, pkg, material, name, overrides );
		} );
	}

	static string SoundPath( UnrealPackage pkg, UnrealExport exp, bool embedded, bool loop )
		=> MakeResourcePath( embedded ? "sounds/maps" : "sounds", pkg.PackageName, exp.FullName, loop ? ".loop.wav" : ".wav" );

	public bool TryGetSoundMountPath( UnrealObjectRef sndRef, bool loop, out string mountPath )
	{
		mountPath = null;
		if ( sndRef.IsNull ) return false;

		if ( sndRef.LocalExport is { } exp && IsSoundExportClass( exp.ClassName )
			&& sndRef.OwnerPackage is { } owner
			&& IsRegisteredPackage( owner, "Maps", MapExtension ) )
		{
			mountPath = $"mount://{Ident}/{SoundPath( owner, exp, true, loop )}.vsnd";
			return true;
		}

		var table = loop ? _loopSoundMountPaths : _soundMountPaths;
		if ( table.TryGet( sndRef, out var p ) )
		{
			mountPath = $"mount://{Ident}/{p}.vsnd";
			return true;
		}
		return false;
	}

	public static bool IsSoundExportClass( string cls ) => string.Equals( cls, "Sound", StringComparison.OrdinalIgnoreCase )
		|| string.Equals( cls, "ProceduralSound", StringComparison.OrdinalIgnoreCase );

	static bool IsSoundClass( string cls ) => IsSoundExportClass( cls )
		|| string.Equals( cls, "SoundGroup", StringComparison.OrdinalIgnoreCase );

	public SoundFile GetOrCreateSound( UnrealPackage contextPkg, UnrealObjectRef sndRef, bool loop, int depth = 0 )
	{
		if ( depth > 4 || !TryResolveObject( contextPkg, sndRef, ".uax", out var pkg, out var exp, classPredicate: IsSoundClass ) )
			return null;

		if ( exp.ClassName.Equals( "SoundGroup", StringComparison.OrdinalIgnoreCase ) )
		{
			foreach ( var child in GetSoundGroupMembers( pkg, exp ) )
			{
				var sound = GetOrCreateSound( pkg, child, loop, depth + 1 );
				if ( sound is { IsError: false } ) return sound;
			}
			return null;
		}

		if ( exp.ClassName.Equals( "ProceduralSound", StringComparison.OrdinalIgnoreCase ) )
		{
			var direct = GetOrCreateSound( pkg, exp, loop );
			if ( direct is { IsError: false } ) return direct;
			var baseRef = UnrealSound.ReadBaseSoundRef( pkg, exp );
			return !baseRef.IsNull ? GetOrCreateSound( pkg, baseRef, loop, depth + 1 ) : null;
		}

		return GetOrCreateSound( pkg, exp, loop );
	}

	SoundFile GetOrCreateSound( UnrealPackage pkg, UnrealExport exp, bool loop )
	{
		string key = ResourceKey( pkg, exp );
		return GetOrBuild( _soundCache, $"{key}|{loop}", () =>
		{
			var paths = loop ? _loopSoundMountPaths : _soundMountPaths;
			var path = IsRegisteredPackage( pkg, "Maps", MapExtension )
				? SoundPath( pkg, exp, true, loop )
				: paths.TryGetRegistered( pkg, exp, out var registered ) ? registered : null;
			if ( path != null )
			{
				var loaded = SoundFile.Load( $"mount://{Ident}/{path}.vsnd" );
				if ( loaded is { IsError: false } ) return loaded;
			}
			string name = $"ue2snd/{pkg.PackageName}/{exp.FullName}{(loop ? ".loop" : "")}".ToLowerInvariant();
			return PackageSoundLoader.BuildSound( pkg, exp, name, loop );
		}, keepMissing: true );
	}

	internal List<(SoundFile Sample, double Weight)> GetLoopingSoundChoices( UnrealPackage pkg, UnrealObjectRef sound )
	{
		if ( !TryResolveObject( pkg, sound, ".uax", out var owner, out var exp, classPredicate: IsSoundClass ) ) return [];
		string cacheKey = ResourceKey( owner, exp );
		if ( _loopingSoundChoices.TryGetValue( cacheKey, out var cached ) )
			return cached;

		var built = Collect( owner, exp, 0 );
		_loopingSoundChoices[cacheKey] = built;
		return built;

		List<(SoundFile Sample, double Weight)> Collect( UnrealPackage package, UnrealExport export, int depth )
		{
			if ( IsSoundExportClass( export.ClassName ) )
			{
				var sample = export.ClassName.Equals( "ProceduralSound", StringComparison.OrdinalIgnoreCase )
					? GetOrCreateSound( package, package.ResolveRef( export.Index + 1 ), true, depth )
					: GetOrCreateSound( package, export, true );
				return sample != null && !sample.IsError ? [(sample, 1d)] : [];
			}

			var samples = new List<(SoundFile Sample, double Weight)>();
			if ( depth >= 4 ) return samples;
			double total = 0;
			foreach ( var member in GetSoundGroupMembers( package, export ) )
			{
				if ( !TryResolveObject( package, member, ".uax", out var memberPackage, out var memberExport, classPredicate: IsSoundClass ) ) continue;
				var reader = memberPackage.CreateExportReader( memberExport, maxBytes: 4096 );
				float likelihood = memberPackage.ReadObjectHeader( reader, memberExport ).GetFloat( "Likelihood", 1f );
				if ( !float.IsFinite( likelihood ) || likelihood <= 0f ) continue;

				var choices = Collect( memberPackage, memberExport, depth + 1 );
				if ( choices.Count == 0 ) continue;
				foreach ( var choice in choices ) samples.Add( (choice.Sample, choice.Weight * likelihood) );
				total += likelihood;
			}

			// Preserve the probability of choosing a nested group regardless of its descendant count.
			for ( int i = 0; i < samples.Count; i++ )
				samples[i] = (samples[i].Sample, samples[i].Weight / total);
			return samples;
		}
	}

	UnrealObjectRef[] GetSoundGroupMembers( UnrealPackage pkg, UnrealExport exp )
		// Publish members before resolving children so cyclic groups never wait on each other's builders.
		=> GetOrBuild( _soundGroups, ResourceKey( pkg, exp ), () => ReadSoundGroup( pkg, exp ).ToArray(), keepMissing: true );

	static IEnumerable<UnrealObjectRef> ReadSoundGroup( UnrealPackage pkg, UnrealExport exp )
	{
		var r = pkg.CreateExportReader( exp );
		var sounds = pkg.ReadObjectHeader( r, exp ).Find( "Sounds" );
		if ( sounds != null )
		{
			foreach ( int index in UnrealProperties.ReadObjectRefArray( sounds, r ) )
				yield return pkg.ResolveRef( index );
		}
		else if ( r.Remaining > 0 )
		{
			// KF1 serializes its native Sounds array immediately after the tagged properties.
			int count = r.ReadCheckedCount( 1, 10000 );
			for ( int i = 0; i < count; i++ )
				yield return pkg.ResolveRef( r.ReadCompactIndex() );
		}
	}

	internal IEnumerable<string> GetNotifySoundPaths( UnrealPackage pkg, UnrealObjectRef sound, int depth = 0 )
	{
		if ( sound.IsNull || depth > 4 ) yield break;
		if ( sound.ClassName.Equals( "SoundGroup", StringComparison.OrdinalIgnoreCase ) )
		{
			if ( TryResolveObject( pkg, sound, ".uax", out var owner, out var group, expectedClass: "SoundGroup" ) )
				foreach ( var child in GetSoundGroupMembers( owner, group ) )
					foreach ( var sample in GetNotifySoundPaths( owner, child, depth + 1 ) )
						yield return sample;
		}
		else if ( TryGetSoundMountPath( sound, false, out var path ) )
			yield return path;
	}

	public Texture ResolveMaterialToTexture( UnrealPackage contextPkg, UnrealObjectRef nodeRef, int depth = 0 )
		=> ResolveMaterialToTexture( contextPkg, nodeRef, out _, depth );

	public Texture ResolveMaterialToTexture( UnrealPackage contextPkg, UnrealObjectRef nodeRef, out string textureKey, int depth = 0 )
	{
		textureKey = null;
		if ( nodeRef.IsNull || depth > 8 )
			return null;

		var owner = nodeRef.OwnerPackage ?? contextPkg;
		if ( !TryResolveObject( owner, nodeRef, ".utx", out var pkg, out var exp, classPredicate: IsMaterialOrTextureClass ) )
			return null;

		if ( IsTextureClass( exp.ClassName ) )
		{
			var direct = GetOrCreateTexture( pkg, pkg.ResolveRef( exp.Index + 1 ), out textureKey );
			if ( direct != null || exp.ClassName.Equals( "Texture", StringComparison.OrdinalIgnoreCase ) )
				return direct;
		}

		var info = UnrealTexture.ReadMaterial( pkg, exp );
		if ( !info.DiffuseRef.IsNull )
		{
			var t = ResolveMaterialToTexture( pkg, info.DiffuseRef, out textureKey, depth + 1 );
			if ( t != null ) return t;
		}
		if ( !info.FallbackRef.IsNull )
			return ResolveMaterialToTexture( pkg, info.FallbackRef, out textureKey, depth + 1 );

		return null;
	}

	public bool TryGetTextureMountPath( UnrealObjectRef texRef, out string mountPath )
	{
		mountPath = null;
		if ( texRef.IsNull ) return false;

		if ( _textureMountPaths.TryGet( texRef, out var p ) )
		{
			mountPath = $"mount://{Ident}/{p}.vtex";
			return true;
		}
		return false;
	}

	public bool TryGetMaterialTextureMountPath( UnrealPackage contextPkg, UnrealObjectRef nodeRef, out string mountPath, int depth = 0 )
	{
		mountPath = null;
		if ( nodeRef.IsNull || depth > 8 ) return false;

		var owner = nodeRef.OwnerPackage ?? contextPkg;
		if ( !TryResolveObject( owner, nodeRef, ".utx", out var pkg, out var exp, classPredicate: IsMaterialOrTextureClass ) )
			return false;

		if ( IsTextureClass( exp.ClassName ) )
			return TryGetTextureMountPath( pkg.ResolveRef( exp.Index + 1 ), out mountPath );

		var info = UnrealTexture.ReadMaterial( pkg, exp );
		if ( !info.DiffuseRef.IsNull && TryGetMaterialTextureMountPath( pkg, info.DiffuseRef, out mountPath, depth + 1 ) )
			return true;
		if ( !info.SelfIlluminationRef.IsNull && TryGetMaterialTextureMountPath( pkg, info.SelfIlluminationRef, out mountPath, depth + 1 ) )
			return true;
		if ( !info.FallbackRef.IsNull && TryGetMaterialTextureMountPath( pkg, info.FallbackRef, out mountPath, depth + 1 ) )
			return true;

		return false;
	}

	public bool TryGetMaterialMountPath( UnrealObjectRef matRef, out string mountPath )
	{
		mountPath = null;
		if ( matRef.IsNull ) return false;

		if ( _materialMountPaths.TryGet( matRef, out var p ) )
		{
			mountPath = $"mount://{Ident}/{p}.vmat";
			return true;
		}
		return false;
	}

	public bool TryGetStaticMeshMountPath( UnrealObjectRef meshRef, out string mountPath )
	{
		mountPath = null;
		if ( meshRef.IsNull ) return false;

		if ( _staticMeshMountPaths.TryGet( meshRef, out var p ) )
		{
			mountPath = $"mount://{Ident}/{p}.vmdl";
			return true;
		}

		return false;
	}

	public bool TryGetSkeletalMeshMountPath( UnrealObjectRef meshRef, out string mountPath )
	{
		mountPath = null;
		if ( meshRef.IsNull || !_skeletalMeshMountPaths.TryGet( meshRef, out var path ) )
			return false;
		mountPath = $"mount://{Ident}/{path}.vmdl";
		return true;
	}

	/// <summary>
	/// Parsed tracks of a MeshAnimation, shared between the meshes that play it.
	/// </summary>
	internal UnrealMeshAnimationData GetAnimationData( UnrealPackage pkg, UnrealExport exp )
	{
		if ( _animationData.TryGetValue( exp, out var cached ) && cached.TryGetTarget( out var data ) )
			return data;

		data = UnrealSkeletalMesh.ReadAnimation( pkg, exp );
		_animationData[exp] = new( data );
		return data;
	}

	internal IEnumerable<UnrealObjectRef> GetSecondaryAnimations( UnrealPackage pkg, UnrealExport mesh, UnrealSkeletalMeshData data,
		IReadOnlyDictionary<string, int> byName )
	{
		// A Clot and a soldier, or two unrelated guns, can share nearly their entire rig.
		// Start with named mesh/animation pairs and the game's companion sets before testing hierarchy.
		var candidates = new List<string>( 4 );
		string stem = mesh.ObjectName;
		if ( stem.EndsWith( "_Trip", StringComparison.OrdinalIgnoreCase ) ) stem = stem[..^5];
		candidates.Add( $"{pkg.PackageName}.{stem}" );
		candidates.Add( $"{pkg.PackageName}.{stem}_anim" );

		string primary = $"{data.DefaultAnim.PackageName}.{data.DefaultAnim.ObjectPath}";
		string linked = GetLinkedAnimation( pkg, mesh );
		if ( linked != null && !linked.Equals( primary, StringComparison.OrdinalIgnoreCase ) && _animations.TryGetValue( linked, out var explicitAnimation ) )
			yield return explicitAnimation;

		candidates.AddRange( GetCompanionAnimations( pkg, mesh, data.DefaultAnim ) );

		foreach ( string key in candidates.Distinct( StringComparer.OrdinalIgnoreCase ) )
		{
			if ( key.Equals( primary, StringComparison.OrdinalIgnoreCase ) || key.Equals( linked, StringComparison.OrdinalIgnoreCase ) || !_animations.TryGetValue( key, out var candidate ) )
				continue;
			(string[] Names, int[] Parents) rig;
			try
			{
				rig = _animationSkeletons.GetOrAdd( candidate.LocalExport, exp => UnrealSkeletalMesh.ReadAnimationSkeleton( candidate.OwnerPackage, exp ) );
			}
			catch ( Exception ex ) when ( ex is IOException or InvalidDataException )
			{
				Log.Warning( $"Could not read animation skeleton {key}: {ex.Message}" );
				continue;
			}
			if ( rig.Names.Length == 0 || !byName.TryGetValue( rig.Names[0], out int root ) || root != 0 ) continue;
			int matching = 1;
			for ( int i = 1; i < rig.Names.Length; i++ )
			{
				if ( !byName.TryGetValue( rig.Names[i], out int index ) ) continue;
				int parent = data.RefSkeleton[index].ParentIndex;
				int animParent = rig.Parents[i];
				if ( parent >= 0 && parent < data.RefSkeleton.Length && animParent >= 0 && animParent < i
					&& rig.Names[animParent].Equals( data.RefSkeleton[parent].Name, StringComparison.OrdinalIgnoreCase ) )
					matching++;
			}
			if ( matching * 4 >= rig.Names.Length * 3 )
				yield return candidate;
		}
	}

	static readonly HashSet<string> TextureClasses = new( StringComparer.OrdinalIgnoreCase )
	{
		"Texture", "FireTexture", "WetTexture", "WaveTexture", "IceTexture", "FractalTexture", "ScriptedTexture"
	};

	static readonly HashSet<string> MaterialClasses = new( StringComparer.OrdinalIgnoreCase )
	{
		"Shader", "FinalBlend", "Combiner", "TexPanner", "VariableTexPanner", "TexRotator", "TexScaler",
		"TexOscillator", "TexEnvMap", "TexCoordSource", "TexMatrix",
		"ColorModifier", "ConstantColor", "FadeColor", "OpacityModifier",
		"MaterialSwitch", "MaterialSequence", "Cubemap"
	};

	public static bool IsTextureClass( string className )
		=> !string.IsNullOrEmpty( className ) && TextureClasses.Contains( className );

	public static bool IsMaterialClass( string className )
		=> !string.IsNullOrEmpty( className ) && MaterialClasses.Contains( className );

	public static bool IsMaterialOrTextureClass( string className )
		=> IsTextureClass( className ) || IsMaterialClass( className );

	static string MakeResourcePath( string root, string packageName, string objectFullName, string ext )
	{
		string relObj = objectFullName.Replace( '.', '/' );
		return $"{root}/{packageName}/{relObj}{ext}".ToLowerInvariant();
	}

	// Match UnrealPackage.FindExport: an exact path wins, and a short name must be unique.
	sealed class ResourcePaths
	{
		readonly Dictionary<string, (string Source, string Path)> exact = new( StringComparer.OrdinalIgnoreCase );
		readonly Dictionary<string, string> aliases = new( StringComparer.OrdinalIgnoreCase );

		public void Add( UnrealPackage package, UnrealExport export, string path )
		{
			if ( !exact.TryAdd( $"{package.PackageName}.{export.FullName}", (package.RelativePath, path) ) ) return;
			string alias = $"{package.PackageName}.{export.ObjectName}";
			if ( !aliases.TryAdd( alias, path ) ) aliases[alias] = null;
		}

		// A local reference can target an export that lost a canonical path collision.
		public bool TryGetRegistered( UnrealPackage package, UnrealExport export, out string path )
		{
			path = null;
			if ( !exact.TryGetValue( $"{package.PackageName}.{export.FullName}", out var entry )
				|| !string.Equals( entry.Source, package.RelativePath, StringComparison.OrdinalIgnoreCase ) ) return false;
			path = entry.Path;
			return true;
		}

		public bool TryGet( UnrealObjectRef reference, out string path )
		{
			if ( reference is { OwnerPackage: { } owner, LocalExport: { } export } )
				return TryGetRegistered( owner, export, out path );

			string key = $"{reference.PackageName}.{reference.ObjectPath}";
			if ( exact.TryGetValue( key, out var entry ) )
			{
				path = entry.Path;
				return true;
			}
			return aliases.TryGetValue( key, out path ) && path != null;
		}

		public void Clear()
		{
			exact.Clear();
			aliases.Clear();
		}
	}
}

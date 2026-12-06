using UnrealEngine2.Unreal;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	IReadOnlyList<Dictionary<string, string>> _scanRoots = [];
	IReadOnlyList<Dictionary<string, string>> _scanReport;
	public IReadOnlyList<Dictionary<string, string>> WorkshopScan
	{
		get
		{
			EnsureWorkshopPackages();
			lock ( _workshopLock )
			{
				if ( !_workshopIndexAvailable ) return [];
				EnsureWorkshopIndex();
				return _scanReport ??= CompleteDependencyScan();
			}
		}
	}

	IReadOnlyList<Dictionary<string,string>> CompleteDependencyScan()
	{
		var records = _scanRoots.ToList();
		var seen = _scanRoots.Where( r => r["Status"] == "Indexed" ).Select( r => r["Package"] ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		var pending = new Queue<string>( records.Where( r => r["Status"] == "Import" ).Select( r => r["Detail"] ) );
		while ( pending.TryDequeue( out string name ) )
		{
			if ( !seen.Add( name ) ) continue;
			var paths = IndexedPaths( name );
			if ( paths.Count > 1 ) ScanRecord( records, name, "", "Ambiguous", "Package name", string.Join( ", ", paths ) );
			foreach ( string path in paths )
			{
				try {
					var dependency = ReadDependencyHeader( path );
					if ( dependency == null ) { ScanRecord( records, name, "", "Error", "Dependency header", path ); continue; }
					foreach ( var imported in ImportNames( dependency ) ) {
						bool installed = IndexedPaths( imported ).Count != 0;
						ScanRecord( records, name, "", installed ? "Import" : "Missing", "Package dependency", imported );
						if ( installed && !seen.Contains( imported ) ) pending.Enqueue( imported );
					}
				}
				catch ( Exception e ) { ScanRecord( records, name, "", "Error", "Dependency header", path + " " + e.Message ); }
			}
		}
		return records;
	}

	static IEnumerable<string> ImportNames( UnrealPackage pkg ) => pkg.Imports.Where( i => i.PackageIndex == 0 && i.ClassName == "Package" )
		.Select( i => i.ObjectName ).Distinct( StringComparer.OrdinalIgnoreCase ).OrderBy( n => n, StringComparer.OrdinalIgnoreCase );

	static void ScanRecord( List<Dictionary<string, string>> scan, string package, string cls, string status, string feature, string detail )
		=> scan.Add( new() { ["Package"] = package, ["Class"] = cls, ["Status"] = status, ["Feature"] = feature, ["Detail"] = detail } );

	void ScanImports( UnrealPackage pkg, List<Dictionary<string, string>> scan )
	{
		ScanRecord( scan, pkg.PackageName, "", "Indexed", "Package", "" );
		if ( IndexedPaths( pkg.PackageName ).Count > 1 )
			ScanRecord( scan, pkg.PackageName, "", "Ambiguous", "Package name", string.Join( ", ", IndexedPaths( pkg.PackageName ) ) );
		foreach ( var name in ImportNames( pkg ) )
			ScanRecord( scan, pkg.PackageName, "", IndexedPaths( name ).Count != 0 ? "Import" : "Missing", "Package dependency", name );
	}

	void ScanOtherClass( UnrealPackage pkg, UnrealExport cls, List<Dictionary<string, string>> scan,
		Dictionary<UnrealExport,(List<UnrealProperty> Props, uint Flags)> cache )
	{
		var chain = Lineage( pkg, cls, includeEngine: true ).ToArray();
		if ( chain.Any( c => c.Package.PackageName.Equals( "KFMod", StringComparison.OrdinalIgnoreCase ) && c.Class.ObjectName.Equals( "KFLevelRules", StringComparison.OrdinalIgnoreCase ) ) )
			IndexLevelRules( pkg, cls, chain, cache );
		var parent = chain[^1].Package.ResolveRef( chain[^1].Class.SuperIndex );
		if ( !parent.IsNull && !parent.PackageName.Equals( "Core", StringComparison.OrdinalIgnoreCase ) )
			ScanRecord( scan, pkg.PackageName, cls.FullName, "Missing", "Superclass", parent.PackageName + "." + parent.ObjectPath );
		var root = chain.FirstOrDefault( c => RetailScripts.Contains( c.Package.PackageName ) );
		ScanRecord( scan, pkg.PackageName, cls.FullName, "Class", "Superclass", root.Class == null ? "" : root.Package.PackageName + "." + root.Class.FullName );
		if ( chain.Any( c => c.Package.PackageName == "Engine" && c.Class.ObjectName == "Projectile" ) )
		{
			var values = ClassDefaults( chain, cache, true );
			var bindings = new Dictionary<string, Func<Dictionary<string,float>, Func<string,string,float>,float>>();
			var gaps = new SortedSet<string>( StringComparer.OrdinalIgnoreCase );
			bool runnable = ReadProjectile( chain, values, "", new(), bindings, gaps );
			ScanRecord( scan, pkg.PackageName, cls.FullName, runnable ? "Available" : "Unsupported", "Projectile lifecycle", "" );
			foreach ( string gap in gaps ) ScanRecord( scan, pkg.PackageName, cls.FullName, "Unsupported", gap.Split( " (" )[0], gap );
			foreach ( string hook in bindings.Keys ) ScanRecord( scan, pkg.PackageName, cls.FullName, "Bound", hook, "" );
		}
		if ( chain.Any( c => c.Package.PackageName == "Engine" && c.Class.ObjectName == "Mutator" ) )
			ScanRecord( scan, pkg.PackageName, cls.FullName, "Unsupported", "Mutator lifecycle", "No installed mutator registration or supported lifecycle binding." );
	}
}

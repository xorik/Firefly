using System.Reflection;

[assembly: AssemblyInformationalVersion(Firefly.ForkInfo.Version)]
[assembly: AssemblyFileVersion("1.0.6.2")]

namespace Firefly
{
	/// <summary>
	/// Marker for tools (e.g. the KSPMemFix Firefly adapter): this build is a fork that already contains the listed fixes,
	/// so an adapter patching vanilla Firefly must skip it. Checked by reflection: Firefly.ForkInfo.SharedMeshBounds == true.
	/// </summary>
	public static partial class ForkInfo
	{
		public const string Fork = "retooled-prs";
		/// <summary>Fork build version: upstream version + "+xk.N" (N = our build number on this upstream version).</summary>
		public const string Version = "1.0.6+xk.2";
		/// <summary>CalculateVesselBounds reads MeshFilter.sharedMesh (no per-renderer mesh copies).</summary>
		public const bool SharedMeshBounds = true;
		/// <summary>GS emulation bakes skinned meshes with useScale (effects of scaled skinned parts stay on the part).</summary>
		public const bool SkinnedBakeScale = true;
	}
}

using System.Reflection;

[assembly: AssemblyInformationalVersion("1.0.6+retooled-sharedmesh")]

namespace Firefly
{
	/// <summary>
	/// Marker for tools (e.g. the KSPMemFix Firefly adapter): this build is a fork that already contains the listed fixes,
	/// so an adapter patching vanilla Firefly must skip it. Checked by reflection: Firefly.ForkInfo.SharedMeshBounds == true.
	/// </summary>
	public static class ForkInfo
	{
		public const string Fork = "retooled-prs";
		/// <summary>CalculateVesselBounds reads MeshFilter.sharedMesh (no per-renderer mesh copies).</summary>
		public const bool SharedMeshBounds = true;
	}
}

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Firefly
{
	/// <summary>
	/// Draws the effect and bowshock passes without a geometry shader stage (Metal / Unity 6 on macOS).
	/// The shader's fallback subshader (tag "FireflyGS"="Emulated") runs gs_geom in a vertex shader, one invocation per
	/// output vertex slot; the source mesh is read from structured buffers. See GSEmulation.cginc.
	/// </summary>
	public class GsEmulation
	{
		// output indices per source triangle, must match FF_INDICES_PER_TRI in MainPass.cginc / BowshockPass.cginc
		const int MainIndicesPerTri = 24;
		const int BowshockIndicesPerTri = 15;
		const int MainPass = 1;
		const int BowshockPass = 2;

		static readonly int PositionsId = Shader.PropertyToID("_FFPositions");
		static readonly int NormalsId = Shader.PropertyToID("_FFNormals");
		static readonly int UVsId = Shader.PropertyToID("_FFUVs");
		static readonly int IndicesId = Shader.PropertyToID("_FFIndices");

		class Entry
		{
			public Renderer renderer;
			public GraphicsBuffer positions, normals, uvs, indices;
			public int triangles;
			public Part part;  // owner of the renderer: its model renderer cache is reset when the proxy is removed
			public MeshRenderer proxy;  // child of renderer.transform: Unity keeps its matrix live, the command buffer is recorded once
			public int mainSubmesh, bowshockSubmesh;  // submeshes of the shared index mesh with 24 / 15 indices per triangle
		}

		// The draws go through a proxy renderer so that Unity supplies the live object-to-world matrix (as DrawRenderer does
		// for the original geometry-shader path); nothing is re-recorded when the vessel moves.
		// ff_vert only uses SV_VertexID (= the index value), so all proxies share one mesh: index buffer 0..N-1,
		// zero positions (anything else that draws it gets degenerate triangles), one submesh per needed index count.
		const string ProxyName = "FireflyGsProxy";
		const int ProxyLayer = 1;  // skipped as an envelope (Utils.CheckLayerModel) and by the airstream depth (layer 0 only)
		static Mesh sharedMesh;
		static int sharedVertexCount;
		static readonly Dictionary<int, int> submeshByCount = new Dictionary<int, int>();
		static readonly List<SubMeshDescriptor> submeshes = new List<SubMeshDescriptor>();
		static readonly Material[] NoMaterials = new Material[0];
		static readonly HashSet<MeshFilter> proxyFilters = new HashSet<MeshFilter>();  // live proxies, re-pointed when the shared mesh grows

		static bool sharedMeshStale;

		/// <summary>Submesh index that draws indices 0..indexCount-1; the mesh itself is (re)built once in Commit</summary>
		static int SharedSubmesh(int indexCount)
		{
			if (submeshByCount.TryGetValue(indexCount, out int sub)) return sub;
			sub = submeshes.Count;
			// explicit vertex range (SetSubMesh with DontRecalculateBounds would leave firstVertex/vertexCount at 0):
			// indices are 0..indexCount-1, so vertices 0..indexCount-1 are used, baseVertex 0
			submeshes.Add(new SubMeshDescriptor(0, indexCount, MeshTopology.Triangles)
			{
				baseVertex = 0,
				firstVertex = 0,
				vertexCount = indexCount,
				bounds = new Bounds(Vector3.zero, Vector3.zero)
			});
			submeshByCount[indexCount] = sub;
			sharedMeshStale = true;
			return sub;
		}

		/// <summary>
		/// After the Add calls of one setup: builds the shared mesh if a new index count was added (GPU only, not readable)
		/// and points all live proxies at it. Runs only at envelope setup, never per frame
		/// </summary>
		public void Commit()
		{
			if (sharedMesh != null && !sharedMeshStale) return;
			int needed = 0;
			for (int i = 0; i < submeshes.Count; i++) needed = Mathf.Max(needed, submeshes[i].indexCount);
			int count = Mathf.Max(sharedVertexCount, 24 * 1024);
			while (count < needed) count *= 2;

			Mesh mesh = new Mesh { name = ProxyName };
			mesh.SetVertexBufferParams(count, new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float16, 4));
			mesh.SetVertexBufferData(new ushort[count * 4], 0, 0, count * 4);
			mesh.SetIndexBufferParams(count, IndexFormat.UInt32);
			int[] iota = new int[count];
			for (int i = 0; i < count; i++) iota[i] = i;
			const MeshUpdateFlags flags = MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontRecalculateBounds;
			mesh.SetIndexBufferData(iota, 0, 0, count, flags);
			mesh.subMeshCount = Mathf.Max(1, submeshes.Count);
			for (int i = 0; i < submeshes.Count; i++) mesh.SetSubMesh(i, submeshes[i], flags);
			mesh.bounds = new Bounds(Vector3.zero, Vector3.one);
			mesh.UploadMeshData(true);  // drop the CPU copy

			Mesh old = sharedMesh;
			sharedMesh = mesh;
			sharedVertexCount = count;
			sharedMeshStale = false;
			proxyFilters.RemoveWhere(f => f == null);
			foreach (MeshFilter mf in proxyFilters) mf.sharedMesh = mesh;
			if (old != null) Object.Destroy(old);
			Logging.Log($"GS emulation: shared proxy mesh {count} indices, {submeshes.Count} submeshes");
		}

		static MeshRenderer CreateProxy(Renderer renderer)
		{
			GameObject go = new GameObject(ProxyName) { layer = ProxyLayer };
			// KSP DragCubeSystem.SetupPartForRender re-layers its part clone but destroys renderers tagged Drag_Hidden before measuring/rendering
			try { go.tag = "Drag_Hidden"; } catch (UnityException) { Logging.Log("GS emulation: tag Drag_Hidden not defined"); }
			go.transform.SetParent(renderer.transform, false);  // identity local transform: localToWorld = the renderer's transform
			MeshFilter filter = go.AddComponent<MeshFilter>();
			filter.sharedMesh = sharedMesh;
			proxyFilters.Add(filter);
			MeshRenderer mr = go.AddComponent<MeshRenderer>();
			mr.sharedMaterials = NoMaterials;  // enabled (so Unity keeps its transform data current) but no material: cameras draw nothing
			mr.shadowCastingMode = ShadowCastingMode.Off;
			mr.receiveShadows = false;
			mr.lightProbeUsage = LightProbeUsage.Off;
			mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
			mr.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
			mr.allowOcclusionWhenDynamic = false;
			// same local bounds as the envelope, so bounds walkers that do not skip layer 1 (e.g. EstimatePartSize) get nothing new
			if (renderer is SkinnedMeshRenderer smr) mr.localBounds = smr.localBounds;
			else if (renderer.TryGetComponent(out MeshFilter rmf) && rmf.sharedMesh != null) mr.localBounds = rmf.sharedMesh.bounds;
			return mr;
		}

		readonly List<Entry> entries = new List<Entry>();
		public bool enabled;

		/// <summary>True if the material runs the fallback subshader (no geometry shaders on this GPU / API)</summary>
		public static bool IsEmulated(Material material)
		{
			return material != null && material.GetTag("FireflyGS", false, "Native") == "Emulated";
		}

		/// <summary>Uploads the renderer's mesh (submesh 0, as DrawRenderer draws it), returns the entry index or -1</summary>
		public int Add(Renderer renderer)
		{
			Mesh mesh = null;
			bool baked = false;
			if (renderer is SkinnedMeshRenderer smr)
			{
				// current pose in the renderer's local (unscaled) space (useScale: true), so that the proxy's full localToWorld
				// (which contains the scale) puts it back where the skinned mesh is drawn. BakeMesh(mesh) alone
				// bakes in world-scale units: drawn with a scaled transform (e.g. lossyScale 125 on some part models) the effect
				// geometry lands scale-times too far from the part -> long trail streaks far from the vessel (screenshot62).
				mesh = new Mesh();
				smr.BakeMesh(mesh, true);
				baked = true;
			}
			else if (renderer.TryGetComponent(out MeshFilter mf)) mesh = mf.sharedMesh;

			if (mesh == null || !mesh.isReadable)
			{
				Logging.Log($"GS emulation: mesh of {renderer.name} missing or not readable, skipping its trail");
				if (baked) Object.Destroy(mesh);
				return -1;
			}

			Vector3[] verts = mesh.vertices;
			Vector3[] normals = mesh.normals;
			Vector2[] uvs = mesh.uv;
			int[] tris = mesh.GetTriangles(0);
			if (baked) Object.Destroy(mesh);
			if (verts.Length == 0 || tris.Length < 3) return -1;
			if (normals.Length != verts.Length) normals = new Vector3[verts.Length];
			if (uvs.Length != verts.Length) uvs = new Vector2[verts.Length];

			Entry e = new Entry { renderer = renderer, triangles = tris.Length / 3 };
			e.positions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, verts.Length, 12);
			e.positions.SetData(verts);
			e.normals = new GraphicsBuffer(GraphicsBuffer.Target.Structured, normals.Length, 12);
			e.normals.SetData(normals);
			e.uvs = new GraphicsBuffer(GraphicsBuffer.Target.Structured, uvs.Length, 8);
			e.uvs.SetData(uvs);
			e.indices = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tris.Length, 4);
			e.indices.SetData(tris);

			e.mainSubmesh = SharedSubmesh(e.triangles * MainIndicesPerTri);
			e.bowshockSubmesh = SharedSubmesh(e.triangles * BowshockIndicesPerTri);
			e.proxy = CreateProxy(renderer);
			e.part = renderer.GetComponentInParent<Part>();

			entries.Add(e);
			return entries.Count - 1;
		}

		/// <summary>
		/// Records the effect and bowshock draws of one envelope through its proxy renderer (live matrix, recorded once).
		/// The mesh buffers are set as globals right before the draws (recording-time state, nothing per frame)
		/// </summary>
		public void Draw(CommandBuffer cb, int index, Material material)
		{
			if (index < 0 || index >= entries.Count) return;
			Entry e = entries[index];
			if (e.renderer == null || e.proxy == null) return;
			cb.SetGlobalBuffer(PositionsId, e.positions);
			cb.SetGlobalBuffer(NormalsId, e.normals);
			cb.SetGlobalBuffer(UVsId, e.uvs);
			cb.SetGlobalBuffer(IndicesId, e.indices);
			cb.DrawRenderer(e.proxy, material, e.mainSubmesh, MainPass);
			cb.DrawRenderer(e.proxy, material, e.bowshockSubmesh, BowshockPass);
		}

		public void Release()
		{
			foreach (Entry e in entries)
			{
				e.positions?.Release();
				e.normals?.Release();
				e.uvs?.Release();
				e.indices?.Release();
				if (e.proxy != null)
				{
					proxyFilters.Remove(e.proxy.GetComponent<MeshFilter>());
					// out of the part hierarchy now (Destroy is deferred to the end of the frame), so a reload in the same frame
					// (Firefly CreateVesselFx: bounds, envelope search) and the part caches never see it
					GameObject go = e.proxy.gameObject;
					go.SetActive(false);
					go.transform.SetParent(null, false);
					Object.Destroy(go);
				}
				if (e.part != null) e.part.ResetModelRenderersCache();
			}
			entries.Clear();
			proxyFilters.RemoveWhere(f => f == null);  // proxies destroyed with their part
			enabled = false;
		}
	}
}

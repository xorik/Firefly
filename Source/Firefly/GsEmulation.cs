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
			public MaterialPropertyBlock props;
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
				// current pose, relative to the renderer transform (without scale, matching localToWorldMatrix below)
				mesh = new Mesh();
				smr.BakeMesh(mesh);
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

			Entry e = new Entry { renderer = renderer, triangles = tris.Length / 3, props = new MaterialPropertyBlock() };
			e.positions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, verts.Length, 12);
			e.positions.SetData(verts);
			e.normals = new GraphicsBuffer(GraphicsBuffer.Target.Structured, normals.Length, 12);
			e.normals.SetData(normals);
			e.uvs = new GraphicsBuffer(GraphicsBuffer.Target.Structured, uvs.Length, 8);
			e.uvs.SetData(uvs);
			e.indices = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tris.Length, 4);
			e.indices.SetData(tris);

			e.props.SetBuffer(PositionsId, e.positions);
			e.props.SetBuffer(NormalsId, e.normals);
			e.props.SetBuffer(UVsId, e.uvs);
			e.props.SetBuffer(IndicesId, e.indices);

			entries.Add(e);
			return entries.Count - 1;
		}

		/// <summary>The matrix Draw bakes for this entry (the renderer's current transform); false if the entry or its renderer is gone</summary>
		public bool TryGetMatrix(int index, out Matrix4x4 m)
		{
			m = Matrix4x4.identity;
			if (index < 0 || index >= entries.Count) return false;
			Entry e = entries[index];
			if (e.renderer == null) return false;
			m = e.renderer.localToWorldMatrix;
			return true;
		}

		/// <summary>Adds the effect and bowshock draws of one envelope (matrix = the renderer's current transform)</summary>
		public void Draw(CommandBuffer cb, int index, Material material)
		{
			if (TryGetMatrix(index, out Matrix4x4 m)) Draw(cb, index, material, m);
		}

		/// <summary>Adds the effect and bowshock draws of one envelope with a matrix from TryGetMatrix</summary>
		public void Draw(CommandBuffer cb, int index, Material material, Matrix4x4 m)
		{
			if (index < 0 || index >= entries.Count) return;
			Entry e = entries[index];
			if (e.renderer == null) return;
			cb.DrawProcedural(m, material, MainPass, MeshTopology.Triangles, e.triangles * MainIndicesPerTri, 1, e.props);
			cb.DrawProcedural(m, material, BowshockPass, MeshTopology.Triangles, e.triangles * BowshockIndicesPerTri, 1, e.props);
		}

		public void Release()
		{
			foreach (Entry e in entries)
			{
				e.positions?.Release();
				e.normals?.Release();
				e.uvs?.Release();
				e.indices?.Release();
			}
			entries.Clear();
			enabled = false;
		}
	}
}

// GSEmulationVert.cginc — vertex shader of the GS emulation. Include at the end of a pass file, after gs_vert/gs_geom.
// The pass defines FF_INDICES_PER_TRI (output index count per source triangle) and uint FFSlot(uint k) (index -> slot).
// Mesh data comes from structured buffers filled by the plugin (positions, normals, uv0, triangle indices).
#ifdef FF_GS_EMULATION
StructuredBuffer<float3> _FFPositions;
StructuredBuffer<float3> _FFNormals;
StructuredBuffer<float2> _FFUVs;
StructuredBuffer<uint> _FFIndices;

GS_DATA ff_vert(uint vid : SV_VertexID)
{
	uint tri = vid / FF_INDICES_PER_TRI;
	uint k = vid - tri * FF_INDICES_PER_TRI;

	GS_INPUT v[3];
	[unroll] for (uint j = 0; j < 3; j++)
	{
		uint idx = _FFIndices[tri * 3 + j];
		VS_INPUT vi;
		vi.position = float4(_FFPositions[idx], 1);
		vi.normal = _FFNormals[idx];
		vi.uv = _FFUVs[idx];
		v[j] = gs_vert(vi);
	}

	FFStream s;
	s.count = 0;
	s.target = FFSlot(k);
	s.hit = false;
	s.outv = (GS_DATA)0;
	gs_geom(v, s);

	// slots the GS did not emit: all 3 vertices of such a triangle collapse to one point outside the clip volume
	if (!s.hit)
	{
		s.outv = (GS_DATA)0;
		s.outv.position = float4(2, 2, 2, 1);
	}
	return s.outv;
}
#endif

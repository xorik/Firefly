// GSEmulation.cginc — run Firefly's geometry shaders on GPUs/APIs without a geometry stage (Metal, Unity 6 on macOS).
// The same gs_geom body is compiled either as a real GS or as a plain function called from a vertex shader
// (ff_vert, see GSEmulationVert.cginc) that is drawn with DrawProcedural: one vertex-shader invocation per output
// vertex slot. Each invocation runs gs_geom for its source triangle and keeps only the vertex appended at its slot.
// Requires gs_geom to never emit more than maxvertexcount vertices and to use a fixed slot layout per source
// triangle (FF_SKIP_TO), which holds after the issue #16 fix.
// Include after the GS_DATA struct.
#ifdef FF_GS_EMULATION
	struct FFStream
	{
		uint count;    // number of vertices appended so far
		uint target;   // slot this invocation outputs
		bool hit;
		GS_DATA outv;
	};
	#define FF_GS_SIGNATURE(maxVerts) void gs_geom(GS_INPUT vertex[3], inout FFStream triStream)
	#define FF_APPEND(x) { if (triStream.count == triStream.target) { triStream.outv = (x); triStream.hit = true; return; } triStream.count++; }
	#define FF_RESTART()
	#define FF_SKIP_TO(n) { triStream.count = max(triStream.count, (uint)(n)); }
#else
	#define FF_GS_SIGNATURE(maxVerts) [maxvertexcount(maxVerts)] void gs_geom(triangle GS_INPUT vertex[3], inout TriangleStream<GS_DATA> triStream)
	#define FF_APPEND(x) triStream.Append(x)
	#define FF_RESTART() triStream.RestartStrip()
	#define FF_SKIP_TO(n)
#endif

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using FireflyAPI;

namespace Firefly
{
	/// <summary>
	/// Stores the data of an fx envelope renderer
	/// </summary>
	public struct FxEnvelopeModel
	{
		public string partName;
		public Renderer renderer;

		public Vector3 modelScale;
		public Vector3 envelopeScaleFactor;

		public FxEnvelopeModel(string partName, Renderer renderer, Vector3 modelScale, Vector3 envelopeScaleFactor)
		{
			this.partName = partName;
			this.renderer = renderer;

			this.modelScale = modelScale;
			this.envelopeScaleFactor = envelopeScaleFactor;
		}
	}

	/// <summary>
	/// Stores the data of an fx particle system instance
	/// </summary>
	public struct FxParticleSystem
	{
		public string name;

		public ParticleSystem system;

		public float offset;
		public bool useHalfOffset;

		public FloatPair rate;
		public FloatPair velocity;

		public FxParticleSystem(string name, ParticleSystem system, float offset, bool useHalfOffset, FloatPair rate, FloatPair velocity)
		{
			this.name = name;

			this.system = system;

			this.offset = offset;
			this.useHalfOffset = useHalfOffset;

			this.rate = rate;
			this.velocity = velocity;
		}
	}

	/// <summary>
	/// Stores the data and instances of the effects
	/// </summary>
	public class AtmoFxVessel
	{
		public List<FxEnvelopeModel> fxEnvelope = new List<FxEnvelopeModel>();

		public CommandBuffer commandBuffer;

		public bool hasParticles = false;

		public List<Material> particleMaterials = new List<Material>();
		public Dictionary<string, FxParticleSystem> allParticles = new Dictionary<string, FxParticleSystem>();
		public List<string> particleKeys = new List<string>();
		public bool areParticlesKilled = false;

		public Camera airstreamCamera;
		public RenderTexture airstreamTexture;

		// airstream depth: drawn by our own command buffer with only the vessel's part renderers (no scenery, no shadows, no depth prepass);
		// the camera itself culls nothing (cullingMask 0) and is enabled only while the effects have strength
		public CommandBuffer depthBuffer;
		public bool depthDirty = true;  // set by vessel events (EventManager) and CreateVesselFx; rebuilt while the effects are active
		public int depthDraws = 0;

		public Vector3[] vesselBounds = new Vector3[8];
		public Vector3 vesselBoundCenter;
		public Vector3 vesselBoundExtents;
		public Vector3 vesselMinCorner = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
		public Vector3 vesselMaxCorner = new Vector3(float.MinValue, float.MinValue, float.MinValue);
		public float vesselBoundRadius;
		public float vesselMaxSize;

		public float baseLengthMultiplier = 1f;

		public Material material;
	}

	/// <summary>
	/// The module which manages the effects for each vessel
	/// </summary>
	public class AtmoFxModule : VesselModule, IFireflyModule
	{
		struct EnvelopeDraw
		{
			public FxEnvelopeModel envelope;
			public BodyColors colors;
			public float randomnessFactor;
			public int emulated;  // index into gsEmulation, -1 = not emulated
			public Color[] colorValues;  // resolved colors, same order as ColorKeys / ColorIds
		}
		readonly List<EnvelopeDraw> envelopeDraws = new List<EnvelopeDraw>();
		readonly GsEmulation gsEmulation = new GsEmulation();

		// shader property ids (the string overloads hash the name on every call)
		static readonly int ModelScaleId = Shader.PropertyToID("_ModelScale");
		static readonly int EnvelopeScaleFactorId = Shader.PropertyToID("_EnvelopeScaleFactor");
		static readonly int RandomnessFactorId = Shader.PropertyToID("_RandomnessFactor");
		static readonly string[] ColorKeys =
		{
			"glow", "glow_hot",
			"trail_primary", "trail_secondary", "trail_tertiary", "trail_streak",
			"wrap_layer", "wrap_streak",
			"shockwave"
		};
		static readonly int[] ColorIds =
		{
			Shader.PropertyToID("_GlowColor"), Shader.PropertyToID("_HotGlowColor"),
			Shader.PropertyToID("_PrimaryColor"), Shader.PropertyToID("_SecondaryColor"), Shader.PropertyToID("_TertiaryColor"), Shader.PropertyToID("_StreakColor"),
			Shader.PropertyToID("_LayerColor"), Shader.PropertyToID("_LayerStreakColor"),
			Shader.PropertyToID("_ShockwaveColor")
		};


		public AtmoFxVessel fxVessel;
		public bool isLoaded = false;

		public bool debugMode = false;

		float lastFixedTime;
		float desiredRate;
		float lastStrength;

		double vslLastAlt;

		public BodyConfig currentBody;

		// override stuff, for use with the API/editors
		public bool OverridePhysics { get; set; }
		public string OverridenBy { get; set; } = "Firefly internals";
		public Vector3 OverrideEntryDirection { get; set; } = Vector3.zero;
		public float OverrideEffectStrength { get; set; } = 0f;
		public float OverrideEffectState { get; set; } = 0f;
		public float OverrideAngleOfAttack { get; set; } = 0f;
		public string OverrideBodyConfigName 
		{ 
			get 
			{
				return _overrideBodyConfig.bodyName;
			} 
			set
			{
				ConfigManager.Instance.TryGetBodyConfig(value, true, out _overrideBodyConfig);
			}
		}
		BodyConfig _overrideBodyConfig;

		// finds the stock handler of the aero FX
		AerodynamicsFX _aeroFX;
		public AerodynamicsFX AeroFX
		{
			get
			{
				// if the private handle isn't assigned yet, then do it now
				if (_aeroFX == null)
				{
					// find the object
					GameObject fxLogicObject = GameObject.Find("FXLogic");
					if (fxLogicObject != null)
						_aeroFX = fxLogicObject.GetComponent<AerodynamicsFX>();  // get the actual FX handling component
				}
				return _aeroFX;
			}
		}

		int reloadDelayFrames= 0;

		public override Activation GetActivation()
		{
			return Activation.LoadedVessels | Activation.FlightScene;
		}

		public void SetOverrideBodyConfig(BodyConfig cfg)
		{
			OverrideBodyConfigName = cfg.bodyName;
			_overrideBodyConfig = cfg;
		}

		public void ResetOverride()
		{
			OverridenBy = "Firefly internals";
			OverrideEntryDirection = Vector3.zero;
			OverrideEffectStrength = 0f;
			OverrideEffectState = 0f;
			OverrideAngleOfAttack = 0f;
			OverrideBodyConfigName = "Default";
		}

		/// <summary>
		/// Loads a vessel, instantiates stuff like the camera and rendertexture, also creates the entry velopes and particle system
		/// </summary>
		public void CreateVesselFx()
		{
			if (!GUI.WindowManager.Instance.fireflyWindow.tgl_EffectToggle) { DropPartialFx(); return; }

			// check if the vessel is actually loaded, and if it has any parts
			if (vessel == null || (!vessel.loaded) || vessel.parts.Count < 1 )
			{
				Logging.Log("Invalid vessel");
				if (vessel == null) return;
				DropPartialFx();
				Logging.Log($"loaded: {vessel.loaded}");
				Logging.Log($"partcount: {vessel.parts.Count}");
				Logging.Log($"atmo: {(vessel.mainBody != null ? vessel.mainBody.atmosphere.ToString() : "no body")}");
				return;
			}

			if (isLoaded) return;

			// check for atmosphere
			if (!vessel.mainBody.atmosphere)
			{
				Logging.Log("MainBody does not have an atmosphere");
				DropPartialFx();
				return;
			}

			// above the atmosphere (e.g. the reload after staging / docking in orbit): LateUpdate would unload it on the same frame
			if (vessel.altitude > vessel.mainBody.atmosphereDepth && !OverridePhysics)
			{
				DropPartialFx();
				return;
			}

			bool onModify = fxVessel != null;

			Logging.Log("Loading vessel " + vessel.name);
			Logging.Log(onModify ? "Using light method" : "Using heavy method");

			Material material;

			if (onModify)
			{
				material = fxVessel.material;
			}
			else
			{
				fxVessel = new AtmoFxVessel();

				// create material
				material = Instantiate(AssetLoader.Instance.globalMaterial);
				fxVessel.material = material;

				// create camera
				GameObject cameraGO = new GameObject("AtmoFxCamera - " + vessel.name);
				fxVessel.airstreamCamera = cameraGO.AddComponent<Camera>();

				fxVessel.airstreamCamera.orthographic = true;
				fxVessel.airstreamCamera.clearFlags = CameraClearFlags.SolidColor;
				fxVessel.airstreamCamera.cullingMask = 0;  // nothing culled: the vessel depth comes from depthBuffer (vessel part renderers only)
				fxVessel.airstreamCamera.renderingPath = RenderingPath.Forward;
				fxVessel.airstreamCamera.depthTextureMode = DepthTextureMode.None;
				fxVessel.airstreamCamera.useOcclusionCulling = false;
				fxVessel.airstreamCamera.allowHDR = false;
				fxVessel.airstreamCamera.allowMSAA = false;
				fxVessel.airstreamCamera.enabled = false;  // switched on by UpdateAirstreamCamera while the effects have strength
				fxVessel.depthBuffer = new CommandBuffer { name = "Firefly Airstream Depth" };
				fxVessel.airstreamCamera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, fxVessel.depthBuffer);

				// create rendertexture
				fxVessel.airstreamTexture = new RenderTexture(512, 512, 1, RenderTextureFormat.Depth);
				fxVessel.airstreamTexture.Create();
				fxVessel.airstreamCamera.targetTexture = fxVessel.airstreamTexture;
			}

			// Check if the fxVessel or material is null
			if (fxVessel == null || material == null)
			{
				Logging.Log("fxVessel/material is null");

				RemoveVesselFx(false);
				return;
			}

			// calculate the vessel bounds
			bool correctBounds = CalculateVesselBounds(fxVessel, vessel, true);
			if (!correctBounds)
			{
				Logging.Log("Recalculating invalid vessel bounds");
				CalculateVesselBounds(fxVessel, vessel, false);
			}
			fxVessel.airstreamCamera.orthographicSize = Mathf.Clamp(fxVessel.vesselBoundExtents.magnitude, 0.3f, 2000f);  // clamp the ortho camera size
			fxVessel.airstreamCamera.farClipPlane = Mathf.Clamp(fxVessel.vesselBoundExtents.magnitude * 2f, 1f, 1000f);  // set the far clip plane so the segment occlusion works

			// set the current body
			UpdateCurrentBody(vessel.mainBody, true);

			// create the command buffer
			InitializeCommandBuffer();

			// reset part cache
			ResetPartModelCache();

			// create the fx envelopes
			UpdateFxEnvelopes();
			fxVessel.material.SetTexture("_AirstreamTex", fxVessel.airstreamTexture);  // Set the airstream depth texture parameter

			// vessel parts may have changed (load, part count change): rebuild the airstream depth draws on the next tick if the effects are active
			fxVessel.depthDirty = true;

			// populate the command buffer
			PopulateCommandBuffer();

			// create the particles
			if (!(bool)ModSettings.I["disable_particles"]) CreateParticleSystems(onModify);  // run the function only if they're enabled in settings

			Logging.Log("Finished loading vessel");
			isLoaded = true;
		}

		public void InitializeCommandBuffer()
		{
			fxVessel.commandBuffer = new CommandBuffer();
			fxVessel.commandBuffer.name = $"Firefly atmospheric effects [{vessel.vesselName}]";
			fxVessel.commandBuffer.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
			CameraManager.Instance.AddCommandBuffer(CameraEvent.AfterForwardAlpha, fxVessel.commandBuffer);
		}
		
		/// <summary>
		/// Populates the command buffer with the envelope
		/// </summary>
		public void PopulateCommandBuffer()
		{
			fxVessel.commandBuffer.Clear();

			Logging.Log("Cleared commandbuffer");
			Logging.Log($"Envelope model count: {fxVessel.fxEnvelope.Count}. Can start populating the commandbuffer.");

			// No geometry shader stage (Metal): the shader's fallback subshader runs the GS in the vertex shader,
			// drawn with DrawRenderer through a proxy renderer under each envelope (live matrix, like the GS path),
			// so the buffer is recorded only on setup and at the effect start / end (UpdateAirstreamCamera).
			gsEmulation.Release();
			gsEmulation.enabled = GsEmulation.IsEmulated(fxVessel.material);
			Logging.Log(gsEmulation.enabled ? "Geometry shaders unavailable, using the vertex shader emulation" : "Using geometry shaders");

			envelopeDraws.Clear();
			for (int i = 0; i < fxVessel.fxEnvelope.Count; i++)
			{
				FxEnvelopeModel envelope = fxVessel.fxEnvelope[i];

				// part overrides
				BodyColors colors = new BodyColors(GetCurrentConfig().colors);  // create the original colors
				if (ConfigManager.Instance.partConfigs.ContainsKey(envelope.partName))
				{
					// if the part has an override config, use it
					Logging.Log("Envelope has a part override config");
					BodyColors overrideColor = ConfigManager.Instance.partConfigs[envelope.partName];

					// override the colors with the PART config
					foreach (string key in overrideColor.fields.Keys)
					{
						if (overrideColor[key] != null) colors[key] = overrideColor[key];
					}
				}

				// is asteroid? if yes set randomness factor to 1, so the shader draws colored streaks
				float randomnessFactor = 0f;
				if (envelope.partName == "PotatoRoid" || envelope.partName == "PotatoComet")
				{
					Logging.Log("Potatoroid - setting the randomness factor to 1");
					randomnessFactor = 1f;
				}

				envelopeDraws.Add(new EnvelopeDraw
				{
					envelope = envelope,
					colors = colors,
					randomnessFactor = randomnessFactor,
					emulated = gsEmulation.enabled ? gsEmulation.Add(envelope.renderer) : -1
				});
			}

			if (gsEmulation.enabled) gsEmulation.Commit();  // shared proxy mesh, once per setup

			// resolve the colors once, the recording only reads these
			for (int i = 0; i < envelopeDraws.Count; i++)
			{
				EnvelopeDraw d = envelopeDraws[i];
				d.colorValues = new Color[ColorKeys.Length];
				for (int k = 0; k < ColorKeys.Length; k++) d.colorValues[k] = d.colors[ColorKeys[k]];
				envelopeDraws[i] = d;
			}
			RecordCommandBuffer();

			Logging.Log("Commandbuffer populated.");
		}

		static bool Same(Vector4 a, Vector4 b)
		{
			return a.x == b.x && a.y == b.y && a.z == b.z && a.w == b.w;
		}

		static bool Same(Color a, Color b)
		{
			return a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;
		}

		/// <summary>
		/// Records the draw commands of all envelopes into the command buffer.
		/// Global values equal to the ones the previous envelope set are not set again (same state at every draw).
		/// </summary>
		public void RecordCommandBuffer()
		{
			if (fxVessel == null || fxVessel.commandBuffer == null) return;
			CommandBuffer cb = fxVessel.commandBuffer;
			cb.Clear();

			bool first = true;
			Vector4 lastModelScale = Vector4.zero, lastScaleFactor = Vector4.zero, lastRandomness = Vector4.zero;
			Color[] lastColors = null;

			for (int i = 0; i < envelopeDraws.Count; i++)
			{
				EnvelopeDraw d = envelopeDraws[i];
				FxEnvelopeModel envelope = d.envelope;
				if (envelope.renderer == null) continue;

				// set model values
				Vector4 modelScale = envelope.modelScale;
				Vector4 scaleFactor = envelope.envelopeScaleFactor;
				Vector4 randomness = Vector2.one * d.randomnessFactor;
				if (first || !Same(modelScale, lastModelScale)) cb.SetGlobalVector(ModelScaleId, modelScale);
				if (first || !Same(scaleFactor, lastScaleFactor)) cb.SetGlobalVector(EnvelopeScaleFactorId, scaleFactor);
				if (first || !Same(randomness, lastRandomness)) cb.SetGlobalVector(RandomnessFactorId, randomness);
				lastModelScale = modelScale;
				lastScaleFactor = scaleFactor;
				lastRandomness = randomness;

				// add commands to set the color properties
				Color[] colors = d.colorValues;
				for (int k = 0; k < colors.Length; k++)
				{
					if (first || !Same(colors[k], lastColors[k])) cb.SetGlobalColor(ColorIds[k], colors[k]);
				}
				lastColors = colors;
				first = false;

				// draw the mesh
				if (!gsEmulation.enabled)
				{
					cb.DrawRenderer(envelope.renderer, fxVessel.material);
				}
				else
				{
					cb.DrawRenderer(envelope.renderer, fxVessel.material, 0, 0);  // glow pass
					// effect + bowshock passes only while the effects are active (they emit nothing below _EntryStrength 50)
					if (d.emulated >= 0 && EffectActive) gsEmulation.Draw(cb, d.emulated, fxVessel.material);
				}
			}
		}

		public void DestroyCommandBuffer()
		{
			if (fxVessel.commandBuffer == null) return;

			CameraManager.Instance.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, fxVessel.commandBuffer);
			fxVessel.commandBuffer.Dispose();
			gsEmulation.Release();

			fxVessel.commandBuffer = null;
		}

		public void ReloadCommandBuffer()
		{
			if (fxVessel.commandBuffer == null)
			{
				Logging.Log("Command buffer is null, cannot reload it");
				return;
			}

			// destroy, reinint and populate
			DestroyCommandBuffer();
			InitializeCommandBuffer();
			PopulateCommandBuffer();
		}

		void ResetPartModelCache()
		{
			for (int i = 0; i < vessel.parts.Count; i++)
			{
				vessel.parts[i].ResetModelRenderersCache();
			}
		}

		/// <summary>
		/// Loops over every part and destroys the MeshRenderer of custom defined envelopes
		/// The meshfilters are left intact, since they actually store the mesh used for effect creation
		/// This method is called when the vessel module is loaded, not when effects are initialized, 
		/// to make sure the envelopes are gone even when effects are unloaded
		/// </summary>
        void CleanupEnvelopeRenderers()
        {
			for (int i = 0; i < vessel.parts.Count; i++)
			{
				Part part = vessel.parts[i];

				Transform[] fxEnvelopes = part.FindModelTransforms("atmofx_envelope");
				if (fxEnvelopes.Length < 1) fxEnvelopes = Utils.FindTaggedTransforms(part);
				if (fxEnvelopes.Length < 1) return;

				for (int j = 0; j < fxEnvelopes.Length; j++)
				{
					if (!fxEnvelopes[j].gameObject.activeInHierarchy) continue;
					if (!fxEnvelopes[j].TryGetComponent(out MeshFilter _)) continue;
					if (!fxEnvelopes[j].TryGetComponent(out MeshRenderer parentRenderer)) continue;

					parentRenderer.enabled = false;
                }
			}
        }

        /// <summary>
        /// Processes one part and creates the envelope mesh for it
        /// </summary>
        void CreatePartEnvelope(Part part)
		{
			// look for defined fx envelopes
			Transform[] fxEnvelopes = part.FindModelTransforms("atmofx_envelope");
			if (fxEnvelopes.Length < 1) fxEnvelopes = Utils.FindTaggedTransforms(part);

			if (fxEnvelopes.Length > 0)
			{
				Logging.Log($"Part {part.name} has a defined effect envelope. Skipping mesh search.");

				for (int j = 0; j < fxEnvelopes.Length; j++)
				{
					// check if active
					if (!fxEnvelopes[j].gameObject.activeInHierarchy) continue;

					if (!fxEnvelopes[j].TryGetComponent(out MeshFilter _)) continue;
					if (!fxEnvelopes[j].TryGetComponent(out MeshRenderer parentRenderer)) continue;

					// create the envelope
					FxEnvelopeModel envelope = new FxEnvelopeModel(
						Utils.GetPartCfgName(part.partInfo.name),
						parentRenderer,
						Vector3.one,
						Vector3.one
						);
					fxVessel.fxEnvelope.Add(envelope);
                }

				// skip model search
				return;
			}

            // if there are no defined envelopes, look for models to use as envelopes
            List<Renderer> models = part.FindModelRenderersCached();
			for (int j = 0; j < models.Count; j++)
			{
				Renderer model = models[j];

				// check if active
				if (!model.gameObject.activeInHierarchy) continue;

				// check for wheel flare
				if (Utils.CheckWheelFlareModel(part, model.gameObject.name)) continue;

				// check for layers
				if (Utils.CheckLayerModel(model.transform)) continue;

				// is skinned
				bool isSkinnedRenderer = model.TryGetComponent(out SkinnedMeshRenderer _);

				if (!isSkinnedRenderer)  // if it's a normal model, check if it has a filter and a mesh
				{
					// try getting the mesh filter
					bool hasMeshFilter = model.TryGetComponent(out MeshFilter filter);
					if (!hasMeshFilter) continue;

					// try getting the mesh
					Mesh mesh = filter.sharedMesh;
					if (mesh == null) continue;
				}

				if (!Utils.IsPartBoundCompatible(part)) continue;

				// create the envelope
				FxEnvelopeModel envelope = new FxEnvelopeModel(
					Utils.GetPartCfgName(part.partInfo.name),
					model,
					Utils.GetModelEnvelopeScale(part, model.transform),
					new Vector3(1.05f, 1.07f, 1.05f));
				fxVessel.fxEnvelope.Add(envelope);
			}
		}

		void UpdateFxEnvelopes()
		{
			Logging.Log($"Updating fx envelopes for vessel {vessel.name}");
			Logging.Log($"Found {vessel.parts.Count} parts on the vessel");

			fxVessel.fxEnvelope.Clear();

			for (int i = 0; i < vessel.parts.Count; i++)
			{
				Part part = vessel.parts[i];
				if (!Utils.IsPartCompatible(part)) continue;

				CreatePartEnvelope(part);
			}
		}

		void CreateParticleSystems(bool onModify)
		{
			Logging.Log("Creating particle systems");

			fxVessel.hasParticles = true;

			// only recreate the particle systems if this is not a ship modification
			if (!onModify)
			{
				for (int i = 0; i < vessel.transform.childCount; i++)
				{
					Transform t = vessel.transform.GetChild(i);

					// TODO: look into other methods of doing this
					// this is stupid, I don't know why this is neccessary but it is
					// to avoid conflict with ShVAK's VaporCones mod, check the name of the transform before destroying it
					if (!t.name.Contains("FireflyPS")) continue;

					if (t.TryGetComponent(out ParticleSystem _)) Destroy(t.gameObject);
				}

				fxVessel.particleMaterials.Clear();
				fxVessel.allParticles.Clear();
				fxVessel.particleKeys.Clear();

				// spawn particle systems
				foreach (string key in ConfigManager.Instance.particleConfigs.Keys)
				{
					ParticleConfig cfg = ConfigManager.Instance.particleConfigs[key];
					CreateParticleSystem(cfg);
				}
			}
		}

		void CreateParticleSystem(ParticleConfig cfg)
		{
			if (!AssetLoader.Instance.loadedTextures.ContainsKey(cfg.mainTexture)) return;
			if (!string.IsNullOrEmpty(cfg.emissionTexture))
				if (!AssetLoader.Instance.loadedTextures.ContainsKey(cfg.emissionTexture)) return;

			if (!(bool)cfg["is_active"])
			{
				Logging.Log($"Skipping particle system {cfg.name}, since it is marked as inactive");
				return;
			}

			// instantiate prefab
			ParticleSystem ps = Instantiate(AssetLoader.Instance.loadedPrefabs[cfg.prefab], vessel.transform).GetComponent<ParticleSystem>();

			// change transform name
			ps.gameObject.name = "_FireflyPS_" + cfg.name;

			// do some init stuff
			ps.transform.localRotation = Quaternion.identity;
			ps.transform.localPosition = fxVessel.vesselBoundCenter;

			ParticleSystem.MainModule mainModule = ps.main;
			FloatPair lifetime = (FloatPair)cfg["lifetime"];
			mainModule.startLifetime = new ParticleSystem.MinMaxCurve(lifetime.x, lifetime.y);

			ParticleSystem.ShapeModule shapeModule = ps.shape;
			shapeModule.scale = fxVessel.vesselBoundExtents * 2f;

			ParticleSystem.VelocityOverLifetimeModule velocityModule = ps.velocityOverLifetime;
			velocityModule.radialMultiplier = 1f;

			UpdateParticleRate(ps, 0f, 0f);

			// set material texture
			ParticleSystemRenderer renderer = ps.GetComponent<ParticleSystemRenderer>();
			renderer.material = new Material(renderer.sharedMaterial);
			renderer.material.SetTexture("_AirstreamTex", fxVessel.airstreamTexture);

			// pick appropriate texture for the particle
			renderer.material.SetTexture("_MainTex", AssetLoader.Instance.loadedTextures[cfg.mainTexture]);

			// set an emission texture, if required
			if (!string.IsNullOrEmpty(cfg.emissionTexture)) 
				renderer.material.SetTexture("_EmissionMap", AssetLoader.Instance.loadedTextures[cfg.emissionTexture]);

			fxVessel.particleMaterials.Add(renderer.material);
			fxVessel.allParticles.Add(cfg.name, new FxParticleSystem()
			{
				name = cfg.name,

				system = ps,

				offset = (float)cfg["offset"],
				useHalfOffset = (bool)cfg["use_half_offset"],

				rate = (FloatPair)cfg["rate"],
				velocity = (FloatPair)cfg["velocity"]
			});
			fxVessel.particleKeys.Add(cfg.name);
		}

		void KillAllParticles()
		{
			if (fxVessel.areParticlesKilled) return;  // no need to constantly kill the particles

			for (int i = 0; i < fxVessel.allParticles.Count; i++)
			{
				UpdateParticleRate(fxVessel.allParticles[fxVessel.particleKeys[i]].system, 0f, 0f);
			}

			fxVessel.areParticlesKilled = true;
		}

		void UpdateParticleRate(ParticleSystem system, float min, float max)
		{
			ParticleSystem.EmissionModule emissionModule = system.emission;
			ParticleSystem.MinMaxCurve rateCurve = emissionModule.rateOverTime;

			rateCurve.constantMin = min;
			rateCurve.constantMax = max;

			emissionModule.rateOverTime = rateCurve;
		}

		void UpdateParticleVel(ParticleSystem system, Vector3 dir, Vector3 relativeVel, FloatPair velocity)
		{
			ParticleSystem.VelocityOverLifetimeModule velocityModule = system.velocityOverLifetime;

			// NOTE: the relative velocity is for vessels which have a large relative velocity to the active vessel
			//       which is used to make the particles move in the correct direction, even for not-active vessels
			velocityModule.x = new ParticleSystem.MinMaxCurve(dir.x * velocity.x + relativeVel.x, dir.x * velocity.y + relativeVel.x);
			velocityModule.y = new ParticleSystem.MinMaxCurve(dir.y * velocity.x + relativeVel.y, dir.y * velocity.y + relativeVel.y);
			velocityModule.z = new ParticleSystem.MinMaxCurve(dir.z * velocity.x + relativeVel.z, dir.z * velocity.y + relativeVel.z);
		}

		void UpdateParticleSystems()
		{
			float entryStrength = GetEntryStrength();
			BodyConfig config = GetCurrentConfig();

			// check if we should actually do the particles
			if (entryStrength < (float)config["particle_threshold"])
			{
				KillAllParticles();
				return;
			}

			fxVessel.areParticlesKilled = false;

			// world velocity
			Vector3 relativeVel = GetRelativeVelocity();  // relative to active vessel
			Vector3 worldVel = OverridePhysics ? -OverrideEntryDirection : -GetEntryVelocity();
			Vector3 direction = vessel.transform.InverseTransformDirection(worldVel);
			float lengthMultiplier = GetLengthMultiplier();
			float halfLengthMultiplier = Mathf.Max(lengthMultiplier * 0.5f, 1f);

			// update for each particle
			desiredRate = Mathf.Clamp01((entryStrength - (float)config["particle_threshold"]) / 600f);
			for (int i = 0; i < fxVessel.allParticles.Count; i++)
			{
				FxParticleSystem particle = fxVessel.allParticles[fxVessel.particleKeys[i]];
				ParticleSystem ps = particle.system;

				// offset
				ps.transform.localPosition = fxVessel.vesselBoundCenter + (direction * particle.offset * (particle.useHalfOffset ? halfLengthMultiplier : lengthMultiplier));

				// rate
				float min = particle.rate.x * desiredRate;
				float max = particle.rate.y * desiredRate;
				UpdateParticleRate(ps, min, max);

				// velocity
				UpdateParticleVel(ps, worldVel, relativeVel, particle.velocity);
			}
		}

		/// <summary>
		/// A part-count reload (RemoveVesselFx(true)) keeps fxVessel with its airstream camera (still enabled if the effects were active)
		/// and clears isLoaded, so neither UpdateAirstreamCamera nor the atmosphere-exit check in LateUpdate reach it.
		/// Called where the reload does not happen: destroys the camera, its depth pass and the rest
		/// </summary>
		void DropPartialFx()
		{
			if (isLoaded || fxVessel == null) return;
			Logging.Log("Effects not reloaded, dropping the kept airstream camera");
			RemoveVesselFx(false, true);
		}

		/// <summary>
		/// Unloads the vessel, removing instances and other things like that
		/// </summary>
		public void RemoveVesselFx(bool onlyEnvelopes = false, bool force = false)
		{
			// cant remove the fx is they are unloaded
			// however there are edge cases where this needs to be triggered while the fx are unloaded, so allow to force it
			if (!isLoaded && !force) return;
			if (fxVessel == null) return;

			isLoaded = false;

			// destroy the commandbuffer
			DestroyCommandBuffer();

			// clear envelope list, no longer needed
			fxVessel.fxEnvelope.Clear();

			if (!onlyEnvelopes)
			{
				// destroy the misc stuff
				if (fxVessel.material != null) Destroy(fxVessel.material);
				if (fxVessel.airstreamCamera != null && fxVessel.depthBuffer != null) fxVessel.airstreamCamera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, fxVessel.depthBuffer);
				if (fxVessel.depthBuffer != null) { fxVessel.depthBuffer.Release(); fxVessel.depthBuffer = null; }
				if (fxVessel.airstreamCamera != null) Destroy(fxVessel.airstreamCamera.gameObject);
				if (fxVessel.airstreamTexture != null)
				{
                    fxVessel.airstreamTexture.Release();
                    Destroy(fxVessel.airstreamTexture);
				}

				// destroy the particles
				for (int i = 0; i < fxVessel.allParticles.Count; i++)
				{
					if (fxVessel.allParticles[fxVessel.particleKeys[i]].system != null)
					{
                        Destroy(fxVessel.allParticles[fxVessel.particleKeys[i]].system.gameObject);
                    }
				}

				lastStrength = 0f;  // reset transition

				fxVessel = null;
			}

			Logging.Log("Unloaded vessel " + vessel.vesselName);
		}

        /// <summary>
        /// Reloads the vessel (simulates unloading and loading again)
        /// </summary>
        public void ReloadVessel()
		{
			RemoveVesselFx(false);
			reloadDelayFrames = Math.Max(reloadDelayFrames, 1);
		}

		/// <summary>
		/// Similar to ReloadVessel(), but it's much lighter since it does not re-instantiate the camera and particles
		/// </summary>
		public void OnVesselPartCountChanged()
		{
			// Mark the vessel for reloading
			RemoveVesselFx(true);
			reloadDelayFrames = Math.Max(reloadDelayFrames, 1);
		}

		public override void OnLoadVessel()
		{
			base.OnLoadVessel();

			// removes the renderers from the custom defined envelopes, since they are not needed and sometimes produce weird issues
			CleanupEnvelopeRenderers();

			reloadDelayFrames = 20;
		}

		public override void OnUnloadVessel()
		{
			base.OnUnloadVessel();

			RemoveVesselFx(false, true);  // also the part-count reload state (isLoaded false, camera kept), see DropPartialFx
		}

		public void OnDestroy()
		{
			// force removal
			RemoveVesselFx(false, true);
		}

		public void Update()
		{
			if (!AssetLoader.Instance.allAssetsLoaded) return;

			// Reload if the vessel is marked for reloading
			if (reloadDelayFrames > 0 && vessel.loaded && !vessel.packed)
			{
				if (--reloadDelayFrames == 0)
				{
					CreateVesselFx();
				}
			}
		}

		public void LateUpdate()
		{
			// Certain things only need to happen if we had a fixed update
			if (Time.fixedTime != lastFixedTime && isLoaded)
			{
				lastFixedTime = Time.fixedTime;

				// update particle stuff like strength and direction
				if (fxVessel.hasParticles) UpdateParticleSystems();

				// position the camera where it can see the entire vessel
				fxVessel.airstreamCamera.transform.position = GetOrthoCameraPosition();
				fxVessel.airstreamCamera.transform.LookAt(vessel.transform.TransformPoint(fxVessel.vesselBoundCenter));

				UpdateMaterialProperties();
				UpdateAirstreamCamera();
			}

			// Check if the ship goes outside of the atmosphere, unload the effects if so
			// (also a part-count reload state: isLoaded false but fxVessel and its airstream camera kept, see DropPartialFx)
			if (vessel.altitude > vessel.mainBody.atmosphereDepth && (isLoaded || fxVessel != null) && !OverridePhysics)
			{
				RemoveVesselFx(false, true);
			}

			// Check if the vessel is not marked for reloading and if it's entering the atmosphere
			double descentRate = vessel.altitude - vslLastAlt;
			vslLastAlt = vessel.altitude;
			if (reloadDelayFrames < 1 && descentRate < 0 && vessel.altitude <= vessel.mainBody.atmosphereDepth && !isLoaded)
			{
				CreateVesselFx();
			}
		}

		/// <summary>
		/// Debug drawings
		/// </summary>
		public void OnGUI()
		{
			if (!debugMode || !isLoaded) return;

			// vessel bounds
			Vector3[] vesselPoints = new Vector3[8];
			for (int i = 0; i < 8; i++)
			{
				vesselPoints[i] = vessel.transform.TransformPoint(fxVessel.vesselBounds[i]);
			}
			DrawingUtils.DrawBox(vesselPoints, Color.green);

			// vessel axes
			Vector3 fwd = vessel.GetFwdVector();
			Vector3 up = vessel.transform.up;
			Vector3 rt = Vector3.Cross(fwd, up);
			DrawingUtils.DrawAxes(vessel.transform.position, fwd, rt, up);

			// camera
			Transform camTransform = fxVessel.airstreamCamera.transform;
			DrawingUtils.DrawArrow(camTransform.position, camTransform.forward, camTransform.right, camTransform.up, Color.magenta);
		}

		/// <summary>
		/// Does the necessary stuff during an SOI change, like enabling/disabling the effects and changing the color configs
		/// Disables the effects on bodies without an atmosphere
		/// Enables the effects if necessary
		/// </summary>
		public void OnVesselSOIChanged(CelestialBody body)
		{
			if (!body.atmosphere)
			{
				RemoveVesselFx();
				return;
			}

			if (!isLoaded)
			{
				CreateVesselFx();
				return;
			}

			UpdateCurrentBody(body, false);
		}

		/// <summary>
		/// Updates the current body, and updates the properties
		/// </summary>
		private void UpdateCurrentBody(CelestialBody body, bool atLoad)
		{
			if (fxVessel != null)
			{
				Logging.Log($"Updating current body for {vessel.name}");

				ConfigManager.Instance.TryGetBodyConfig(body.name, true, out BodyConfig cfg);
				currentBody = cfg;
				
				if (!atLoad)
				{
					// reset the commandbuffer
					DestroyCommandBuffer();
					InitializeCommandBuffer();
					PopulateCommandBuffer();
				}
			}
		}

		float lastEntryStrength;  // the _EntryStrength last set on the material (UpdateMaterialProperties)
		const float ShaderMinEntryStrength = 50f;  // MainPass gs_geom emits nothing below this (BowshockPass: below 1000)
		static Material depthMaterial;

		/// <summary>True while the effects have strength: the airstream camera renders and the emulated passes are recorded</summary>
		bool EffectActive => fxVessel != null && fxVessel.airstreamCamera != null && fxVessel.airstreamCamera.enabled;

		/// <summary>
		/// Vessel renderers may have changed (EventManager: onVesselWasModified, onFairingsDeployed, onStageActivate).
		/// Rebuilt at the next physics tick while the effects are active, else at their next start
		/// </summary>
		public void OnVesselRenderersChanged()
		{
			if (fxVessel != null) fxVessel.depthDirty = true;
		}

		/// <summary>
		/// Called once per physics tick from LateUpdate after UpdateMaterialProperties (Firefly's own strength update).
		/// Detects the start / end of the effect (strength crossing a threshold, value hysteresis) and acts only on those
		/// transitions and on depthDirty; no timers, no walks otherwise
		/// </summary>
		void UpdateAirstreamCamera()
		{
			if (fxVessel == null || fxVessel.airstreamCamera == null) return;
			bool active = fxVessel.airstreamCamera.enabled;
			bool next;
			if (OverridePhysics) next = OverrideEffectStrength > 0f;
			else
			{
				// start above 0.5 % of strength_base, end below 0.25 %; never off while the shader can still draw
				float threshold = (active ? 0.0025f : 0.005f) * (float)ModSettings.I["strength_base"];
				next = lastStrength > threshold || lastEntryStrength >= ShaderMinEntryStrength;
			}

			if (next && (!active || fxVessel.depthDirty)) BuildDepthBuffer();  // effect start, or vessel renderers changed while active
			if (next == active) return;

			fxVessel.airstreamCamera.enabled = next;
			if (gsEmulation.enabled) RecordCommandBuffer();  // add / drop the emulated effect + bowshock draws
		}

		void BuildDepthBuffer()
		{
			if (depthMaterial == null)
			{
				Shader sh = Shader.Find("KSP/Unlit") ?? Shader.Find("Unlit/Color") ?? Shader.Find("Hidden/Internal-Colored");
				depthMaterial = new Material(sh) { name = "Firefly airstream depth" };
				if (depthMaterial.HasProperty("_Color")) depthMaterial.SetColor("_Color", Color.white);
			}
			CommandBuffer cb = fxVessel.depthBuffer;
			cb.Clear();
			int draws = 0;
			for (int i = 0; i < vessel.parts.Count; i++)
			{
				vessel.parts[i].ResetModelRenderersCache();  // jettisoned shrouds / deployed fairings leave the part hierarchy
				List<Renderer> rs = vessel.parts[i].FindModelRenderersCached();
				for (int j = 0; j < rs.Count; j++)
				{
					Renderer r = rs[j];
					if (r == null || !r.enabled || !r.gameObject.activeInHierarchy || r.gameObject.layer != 0) continue;
					Mesh m = null;
					if (r is SkinnedMeshRenderer smr) m = smr.sharedMesh;
					else if (r is MeshRenderer) { MeshFilter mf = r.GetComponent<MeshFilter>(); if (mf != null) m = mf.sharedMesh; }
					if (m == null) continue;
					for (int s = 0; s < m.subMeshCount; s++) { cb.DrawRenderer(r, depthMaterial, s, 0); draws++; }
				}
			}
			fxVessel.depthDirty = false;
			if (fxVessel.depthDraws != draws) Logging.Log("Airstream depth: " + draws + " draws for " + vessel.parts.Count + " parts");
			fxVessel.depthDraws = draws;
		}

		/// <summary>
		/// Updates the material properties
		/// </summary>
		void UpdateMaterialProperties()
		{
			float entryStrength = GetEntryStrength();
			BodyConfig config = GetCurrentConfig();

			// calculate view-projection matrix for the airstream camera
			Matrix4x4 V = fxVessel.airstreamCamera.worldToCameraMatrix;
			Matrix4x4 P = GL.GetGPUProjectionMatrix(fxVessel.airstreamCamera.projectionMatrix, true);
			Matrix4x4 VP = P * V;

			// update the particle properties, setting the VP matrix separately
			for (int i = 0; i < fxVessel.particleMaterials.Count; i++)
			{
				fxVessel.particleMaterials[i].SetMatrix("_AirstreamVP", VP);
			}

			// update the material with dynamic properties
			fxVessel.material.SetVector("_Velocity", OverridePhysics ? OverrideEntryDirection : GetEntryVelocity());
			fxVessel.material.SetFloat("_EntryStrength", entryStrength);
			lastEntryStrength = entryStrength;
			fxVessel.material.SetMatrix("_AirstreamVP", VP);

			fxVessel.material.SetInt("_Hdr", CameraManager.Instance.ActualHdrState ? 1 : 0);
			fxVessel.material.SetFloat("_FxState", OverridePhysics ? OverrideEffectState : AeroFX.state);
			fxVessel.material.SetFloat("_AngleOfAttack", OverridePhysics ? OverrideAngleOfAttack : Utils.GetAngleOfAttack(vessel));

			fxVessel.material.SetInt("_DisableBowshock", (bool)ModSettings.I["disable_bowshock"] ? 1 : 0);

			fxVessel.material.SetFloat("_LengthMultiplier", GetLengthMultiplier());
			fxVessel.material.SetFloat("_OpacityMultiplier", (float)config["opacity_multiplier"]);
			fxVessel.material.SetFloat("_GlowMultiplier", (float)config["glow_multiplier"]);
			fxVessel.material.SetFloat("_WrapOpacityMultiplier", (float)config["wrap_opacity_multiplier"]);
			fxVessel.material.SetFloat("_WrapFresnelModifier", (float)config["wrap_fresnel_modifier"]);

			fxVessel.material.SetFloat("_StreakProbability", (float)config["streak_probability"]);
			fxVessel.material.SetFloat("_StreakThreshold", (float)config["streak_threshold"]);
		}

		/// <summary>
		/// Calculates the total bounds of the entire vessel
		/// Returns if the calculation resulted in a correct bounding box
		/// </summary>
		bool CalculateVesselBounds(AtmoFxVessel fxVessel, Vessel vsl, bool doChecks)
		{
			// reset the corners
			fxVessel.vesselMaxCorner = new Vector3(float.MinValue, float.MinValue, float.MinValue);
			fxVessel.vesselMinCorner = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);

			for (int i = 0; i < vsl.parts.Count; i++)
			{
				if ((!Utils.IsPartBoundCompatible(vsl.parts[i])) && doChecks) continue;

				List<Renderer> renderers = vsl.parts[i].FindModelRenderersCached();
				for (int r = 0; r < renderers.Count; r++)
				{
					if (renderers[r] == null || Utils.CheckLayerModel(renderers[r].transform)) continue;  // layer 1 (incl. GS emulation proxies) first: `.mesh` below would clone their mesh
					if (!renderers[r].gameObject.activeInHierarchy) continue;

					// try getting the mesh filter
					bool hasFilter = renderers[r].TryGetComponent(out MeshFilter meshFilter);

					// is skinned
					bool isSkinnedRenderer = renderers[r].TryGetComponent(out SkinnedMeshRenderer skinnedModel);

					if (!isSkinnedRenderer)  // if it's a normal model, check if it has a filter and a mesh
					{
						if (!hasFilter) continue;
						if (meshFilter.mesh == null) continue;
					}

					// check if the mesh is legal
					if (Utils.CheckLayerModel(renderers[r].transform)) continue;

					// get the corners of the mesh
					Bounds modelBounds = isSkinnedRenderer ? skinnedModel.localBounds : meshFilter.mesh.bounds;
					Vector3[] corners = Utils.GetBoundCorners(modelBounds);

					// create the transformation matrix
					// part -> world -> vessel
					Matrix4x4 matrix = vsl.transform.worldToLocalMatrix * renderers[r].transform.localToWorldMatrix;

					Vector3[] vesselCorners = new Vector3[8];

					// iterate through each corner and multiply by the matrix
					for (int c = 0; c < 8; c++)
					{
						Vector3 v = matrix.MultiplyPoint3x4(corners[c]);

						vesselCorners[c] = v;

						// update the vessel bounds
						fxVessel.vesselMinCorner = Vector3.Min(fxVessel.vesselMinCorner, v);
						fxVessel.vesselMaxCorner = Vector3.Max(fxVessel.vesselMaxCorner, v);
					}
				}
			}

			if (fxVessel.vesselMaxCorner.x == float.MinValue) return false;  // return false if the corner hasn't changed

			Vector3 vesselSize = new Vector3(
				Mathf.Abs(fxVessel.vesselMaxCorner.x - fxVessel.vesselMinCorner.x),
				Mathf.Abs(fxVessel.vesselMaxCorner.y - fxVessel.vesselMinCorner.y),
				Mathf.Abs(fxVessel.vesselMaxCorner.z - fxVessel.vesselMinCorner.z)
			);

			Bounds bounds = new Bounds(fxVessel.vesselMinCorner + vesselSize / 2f, vesselSize);

			fxVessel.vesselBounds = Utils.GetBoundCorners(bounds);
			fxVessel.vesselMaxSize = Mathf.Max(vesselSize.x, vesselSize.y, vesselSize.z);
			fxVessel.vesselBoundCenter = bounds.center;
			fxVessel.vesselBoundExtents = vesselSize / 2f;
			fxVessel.vesselBoundRadius = fxVessel.vesselBoundExtents.magnitude;

			CalculateBaseLengthMultiplier();  // done after calculating bounds

			return true;
		}

		/// <summary>
		/// Returns the correct bodyconfig to use, depending on whether the override is on
		/// </summary>
		/// <returns></returns>
		BodyConfig GetCurrentConfig()
		{
			if (OverridePhysics)
			{
				if (_overrideBodyConfig != null) return _overrideBodyConfig;
				else return ConfigManager.Instance.DefaultConfig;
			} else
			{
				return currentBody;
			}
		}

		/// <summary>
		/// Returns the velocity direction
		/// </summary>
		Vector3 GetEntryVelocity()
		{
			return vessel.srf_velocity.normalized;
		}

		/// <summary>
		/// Returns the relative velocity of the vessel, relative to the active vessel (target vel)
		/// </summary>
		/// <returns></returns>
		public Vector3 GetRelativeVelocity()
		{
			if (vessel.isActiveVessel)
			{
				// if the vessel is the active vessel, then return zero
				return Vector3.zero;
			}

			Vector3 activeVslVelocity = FlightGlobals.ActiveVessel.srf_velocity;
			Vector3 thisVelocity = vessel.srf_velocity;
			
			return thisVelocity - activeVslVelocity;
		}

		/// <summary>
		/// Returns the strength of the effects
		/// </summary>
		public float GetEntryStrength()
		{
			BodyConfig config = GetCurrentConfig();

			// Pretty much just the FxScalar, but scaled with the strength base value, with an added modifier for the mach effects, and offset by the planet pack cfg
			float transitionOffset = config.planetPack.transitionOffset * AeroFX.state;
			float fxScalar = AeroFX.FxScalar + transitionOffset;
			fxScalar *= Mathf.Lerp(0.13f, 1f, AeroFX.state);

			// add additional value (only for reentry state), for faster transition
			fxScalar += Mathf.Min((float)vessel.dynamicPressurekPa * 10f, 0.2f) * AeroFX.state;

			// make sure to clamp the value to 1
			fxScalar = Mathf.Min(fxScalar, 1f);

			// scale with base
			float strength = fxScalar * (float)ModSettings.I["strength_base"];

			// Smoothly interpolate the last frame's and this frame's results
			// automatically adjusts the t value based on how much the results differ
			float delta = Mathf.Abs(strength - lastStrength) / (float)ModSettings.I["strength_base"];
			strength = Mathf.Lerp(lastStrength, strength, TimeWarp.deltaTime * (1f + delta * 2f));

			lastStrength = strength;

			if (OverridePhysics)
			{
				return OverrideEffectStrength * (float)config["strength_multiplier"];
			} else
			{
				return strength * (float)config["strength_multiplier"];
			}
		}

		/// <summary>
		/// Calculates the base length multiplier, with the vessel's radius
		/// </summary>
		void CalculateBaseLengthMultiplier()
		{
			// the Apollo capsule has a radius of around 2, which makes it a good reference
			float baseRadius = fxVessel.vesselBoundRadius / 2f;

			// gets the final result
			// for example, if the base radius is 2 then the result will be 1.4
			// or if the base radius is 3 then the result will be 1.8
			fxVessel.baseLengthMultiplier = 1f + (baseRadius - 1f) * 0.3f;
		}

		/// <summary>
		/// Calculates the length multiplier based on the base multiplier and current body config
		/// </summary>
		float GetLengthMultiplier()
		{
			return fxVessel.baseLengthMultiplier * (float)GetCurrentConfig()["length_multiplier"] * (float)ModSettings.I["length_mult"];
		}

		/// <summary>
		/// Returns the camera position adjusted for an orhtographic projection
		/// </summary>
		Vector3 GetOrthoCameraPosition()
		{
			float maxExtent = fxVessel.vesselBoundRadius;
			float distance = maxExtent * 1.1f;

			Vector3 dir = OverridePhysics ? OverrideEntryDirection : GetEntryVelocity();
			Vector3 localPos = fxVessel.vesselBoundCenter + distance * vessel.transform.InverseTransformDirection(dir);

			return vessel.transform.TransformPoint(localPos);
		}
	}
}

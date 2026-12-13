#if COM_UNITY_RENDER_PIPELINES_UNIVERSAL
using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using AeternumGames.Chisel.Import.Source.ValveMapFormat2006;

namespace AeternumGames.Chisel.Import.Source
{
	/// <summary>
	/// Renders <see cref="SourceFog"/> over the frame. Does nothing for a camera whose volumes don't turn it on.
	/// <para>
	/// A <see cref="SourceSkyCamera"/>'s companion is fogged with the sky camera's own fog instead of the level's.
	/// </para>
	/// </summary>
	[DisallowMultipleRendererFeature("Source Fog")]
	public sealed class SourceFogFeature : ScriptableRendererFeature
	{
		[SerializeField] Shader m_Shader;

		/// <summary>The shader that fogs the frame (Runtime/Shaders/SourceFog.shader).</summary>
		public Shader Shader
		{
			get => m_Shader;
			set => m_Shader = value;
		}

		SourceFogPass m_Pass;
		Material m_Material;

		public override void Create()
		{
			m_Pass?.Dispose();
			// Before post processing, so exposure measures the fogged frame, as in Source
			m_Pass = new SourceFogPass { renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing };
		}

		public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
		{
			if (m_Shader == null || m_Pass == null)
				return;
			if (m_Material == null)
			{
				m_Material = CoreUtils.CreateEngineMaterial(m_Shader);
				if (m_Material == null)
					return;
			}
			m_Pass.Material = m_Material;
			m_Pass.ConfigureInput(ScriptableRenderPassInput.Depth);
			renderer.EnqueuePass(m_Pass);
		}

		protected override void Dispose(bool disposing)
		{
			m_Pass?.Dispose();
			m_Pass = null;
			CoreUtils.Destroy(m_Material);
			m_Material = null;
		}
	}

	sealed class SourceFogPass : ScriptableRenderPass, IDisposable
	{
		static readonly int s_Color          = UnityEngine.Shader.PropertyToID("_SourceFogColor");
		static readonly int s_ColorSecondary = UnityEngine.Shader.PropertyToID("_SourceFogColorSecondary");
		static readonly int s_Params         = UnityEngine.Shader.PropertyToID("_SourceFogParams");
		static readonly int s_Direction      = UnityEngine.Shader.PropertyToID("_SourceFogDirection");
		// Bound explicitly instead of using SampleSceneDepth, so the pass reads the depth texture it declared
		static readonly int s_Depth          = UnityEngine.Shader.PropertyToID("_SourceFogDepth");

		public Material Material { get; set; }

		public SourceFogPass()
		{
			profilingSampler = new ProfilingSampler("Source Fog");
			requiresIntermediateTexture = true;
		}

		sealed class PassData
		{
			public Material Material;
			public TextureHandle Source, Depth;
			public Color Color, ColorSecondary;
			public Vector4 Params, Direction;
		}

		public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
		{
			if (Material == null)
				return;

			var resourceData = frameData.Get<UniversalResourceData>();
			var cameraData   = frameData.Get<UniversalCameraData>();
			if (resourceData.isActiveTargetBackBuffer)
				return;
			var camera = cameraData.camera;
			if (camera == null)
				return;

			// Reflection probe bakes and previews are not fogged: fog depends on the viewer's distance, and a baked
			// probe is viewed from everywhere
			if (camera.cameraType == CameraType.Reflection || camera.cameraType == CameraType.Preview)
				return;

			// The 3D skybox view uses its own fog
			Color color, colorSecondary;
			Vector4 parameters, direction;
			if (!SourceSkyCamera.TryGetSkyFog(camera, out color, out colorSecondary, out parameters, out direction))
			{
				var settings = VolumeManager.instance.stack.GetComponent<SourceFog>();
				if (settings == null || !settings.IsActive())
					return;
				color          = settings.color.value;
				colorSecondary = settings.colorSecondary.value;
				parameters     = new Vector4(settings.start.value, settings.end.value, settings.maxDensity.value,
											 settings.blend.value ? 1 : 0);
				direction      = settings.direction.value.normalized;
			}
			if (parameters.z <= 0 || parameters.y <= parameters.x)
				return;

			// Without depth every pixel would get the same fog, so the view is skipped
			var depth = resourceData.cameraDepthTexture;
			if (!depth.IsValid())
				return;

			var source = resourceData.activeColorTexture;
			var destinationDesc = renderGraph.GetTextureDesc(source);
			destinationDesc.name        = "Source Fog";
			destinationDesc.format      = GraphicsFormat.R16G16B16A16_SFloat;
			destinationDesc.msaaSamples = MSAASamples.None;
			destinationDesc.clearBuffer = false;
			var destination = renderGraph.CreateTexture(destinationDesc);

			using (var builder = renderGraph.AddRasterRenderPass<PassData>("Source Fog", out var data, profilingSampler))
			{
				data.Material       = Material;
				data.Source         = source;
				data.Depth          = depth;
				data.Color          = color;
				data.ColorSecondary = colorSecondary;
				data.Params         = parameters;
				data.Direction      = direction;

				builder.UseTexture(source, AccessFlags.Read);
				// ConfigureInput only makes the renderer produce depth; the pass must also declare it to read it
				builder.UseTexture(depth, AccessFlags.Read);
				builder.SetRenderAttachment(destination, 0, AccessFlags.Write);
				builder.SetRenderFunc((PassData pass, RasterGraphContext context) =>
				{
					pass.Material.SetColor(s_Color, pass.Color);
					pass.Material.SetColor(s_ColorSecondary, pass.ColorSecondary);
					pass.Material.SetVector(s_Params, pass.Params);
					pass.Material.SetVector(s_Direction, pass.Direction);
					pass.Material.SetTexture(s_Depth, pass.Depth);
					Blitter.BlitTexture(context.cmd, pass.Source, new Vector4(1, 1, 0, 0), pass.Material, 0);
				});
			}
			resourceData.cameraColor = destination;
		}

		public void Dispose() { }
	}
}
#endif

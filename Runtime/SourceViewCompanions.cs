using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
	/// <summary>
	/// A second view rendered into a texture before each camera that shows the level, used for the 3D skybox and the
	/// water reflection. URP can't render recursively, and can't stack cameras with deferred rendering or in the Scene
	/// view, so each camera gets a hidden companion camera:
	/// <list type="bullet">
	/// <item>In play mode, a game camera's companion is an enabled camera with a lower depth, posed in
	/// <see cref="RenderPipelineManager.beginContextRendering"/>. A new camera gets its companion from the next frame.</item>
	/// <item>In edit mode, game camera companions are rendered on request from EditorApplication.update.</item>
	/// <item>A Scene view's companion is rendered on request in SceneView.beforeSceneGui.</item>
	/// </list>
	/// </summary>
	public sealed class SourceViewCompanions : IDisposable
	{
		/// <summary>Poses a camera's companion (position, rotation, projection) before it renders; false leaves it out</summary>
		public delegate bool PoseCompanion(Camera camera, Camera companion);

		sealed class View
		{
			public Camera companion;
			public RenderTexture target;
			// The camera's pose and time of the last render. In edit mode a companion is only redrawn when its camera
			// moved, or at the idle rate.
			public Matrix4x4 renderedFor = Matrix4x4.zero;
			public double renderedAt;
		}

		/// <summary>
		/// The player loop renders the enabled companions. Outside play mode it doesn't run, and a Game view repaint
		/// only draws cameras that target the screen.
		/// </summary>
		static bool PlayerLoopRenders
		{
#if UNITY_EDITOR
			get { return Application.isPlaying; }
#else
			get { return true; }
#endif
		}

		// How often an unmoved view is redrawn in edit mode, to pick up edits to the level
		const double kIdleRedrawSeconds = 0.25;

		readonly string name;
		readonly PoseCompanion pose;
		readonly bool shadows;
		readonly Dictionary<Camera, View> views = new();
		// An update in progress can still call this once after Dispose
		bool disposed;

		// Every companion camera of every kind, so companions never get companions of their own
		static readonly HashSet<Camera> companions = new();

		/// <param name="name">What the companions and their textures are called</param>
		/// <param name="pose">Poses a companion for its camera</param>
		/// <param name="shadows">The companions render shadows</param>
		public SourceViewCompanions(string name, PoseCompanion pose, bool shadows)
		{
			this.name = name;
			this.pose = pose;
			this.shadows = shadows;
			RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
#if UNITY_EDITOR
			UnityEditor.SceneView.beforeSceneGui += OnBeforeSceneGui;
			UnityEditor.EditorApplication.update += OnEditorUpdate;
#endif
		}

		public void Dispose()
		{
			disposed = true;
			RenderPipelineManager.beginContextRendering -= OnBeginContextRendering;
#if UNITY_EDITOR
			UnityEditor.SceneView.beforeSceneGui -= OnBeforeSceneGui;
			UnityEditor.EditorApplication.update -= OnEditorUpdate;
#endif
			foreach (var view in views.Values)
				Release(view);
			views.Clear();
		}

		/// <summary>The camera is a companion, of these views or of any other kind</summary>
		public static bool IsCompanion(Camera camera)
		{
			return camera != null && companions.Contains(camera);
		}

		/// <summary>
		/// The camera is a companion of these views, not of another kind
		/// (<see cref="SourceSkyCamera.TryGetSkyFog"/> uses this to tell sky views from water reflections).
		/// </summary>
		public bool IsOwnCompanion(Camera camera)
		{
			if (camera == null)
				return false;
			foreach (var view in views.Values)
			{
				if (view.companion == camera)
					return true;
			}
			return false;
		}

		/// <summary>What the camera's companion rendered for it, or null when it has none yet</summary>
		public RenderTexture TargetOf(Camera camera)
		{
			if (camera == null || !views.TryGetValue(camera, out var view) || view.target == null || !view.target.IsCreated())
				return null;
			return view.target;
		}

		// Game cameras that render to the screen, and Scene views
		bool Serves(Camera camera)
		{
			if (camera == null || companions.Contains(camera))
				return false;
			if (camera.cameraType == CameraType.SceneView)
				return true;
			return camera.cameraType == CameraType.Game && camera.targetTexture == null;
		}

		void OnBeginContextRendering(ScriptableRenderContext context, List<Camera> cameras)
		{
			if (disposed)
				return;
			BeginFrame(cameras);
		}

		/// <summary>Poses the companions of the frame's game cameras, and forgets destroyed cameras</summary>
		internal void BeginFrame(List<Camera> cameras)
		{
			foreach (var camera in cameras)
			{
				if (camera.cameraType != CameraType.Game || !Serves(camera))
					continue;
				var view = ViewOf(camera);
				if (!PlayerLoopRenders)
					continue;   // OnEditorUpdate renders it
				view.companion.targetTexture = view.target;
				view.companion.enabled = pose(camera, view.companion);
			}
			ForgetDestroyedCameras();
		}

		/// <summary>
		/// Renders the camera's companion now, for Scene views and cameras rendered with
		/// RenderPipeline.SubmitRenderRequest. Returns the rendered texture, or null when nothing was rendered.
		/// </summary>
		public RenderTexture RenderNow(Camera camera)
		{
			if (disposed || !Serves(camera))
				return null;
			var view = ViewOf(camera);
			view.companion.enabled = false;
			view.companion.targetTexture = null;
			if (!pose(camera, view.companion))
				return null;
			var request = new UniversalRenderPipeline.SingleCameraRequest { destination = view.target };
			if (!RenderPipeline.SupportsRenderRequest(view.companion, request))
				return null;
			RenderPipeline.SubmitRenderRequest(view.companion, request);
			view.renderedFor = camera.transform.localToWorldMatrix;
			view.renderedAt = Time.realtimeSinceStartupAsDouble;
			return view.target;
		}

#if UNITY_EDITOR
		/// <summary>
		/// Renders the game cameras' companions in edit mode. Not in <see cref="OnBeginContextRendering"/>, which is
		/// already inside RenderPipeline.Render.
		/// </summary>
		void OnEditorUpdate()
		{
			if (disposed || PlayerLoopRenders)
				return;
			var now = Time.realtimeSinceStartupAsDouble;
			foreach (var camera in Camera.allCameras)
			{
				if (camera == null || camera.cameraType != CameraType.Game || !Serves(camera))
					continue;
				if (views.TryGetValue(camera, out var view) &&
					view.renderedFor == camera.transform.localToWorldMatrix &&
					now - view.renderedAt < kIdleRedrawSeconds)
					continue;
				RenderNow(camera);
			}
			ForgetDestroyedCameras();
		}

		void OnBeforeSceneGui(UnityEditor.SceneView sceneView)
		{
			if (Event.current == null || Event.current.type != EventType.Repaint)
				return;
			RenderNow(sceneView.camera);
		}
#endif

		View ViewOf(Camera camera)
		{
			if (!views.TryGetValue(camera, out var view))
			{
				var gameObject = new GameObject(name + " for " + camera.name) { hideFlags = HideFlags.HideAndDontSave };
				var companion = gameObject.AddComponent<Camera>();
				companion.enabled = false;
				var data = gameObject.AddComponent<UniversalAdditionalCameraData>();
				data.renderPostProcessing = false;
				data.renderShadows = shadows;
				data.antialiasing = AntialiasingMode.None;
				data.requiresColorOption = CameraOverrideOption.Off;
				// SourceFogFeature needs depth
				data.requiresDepthOption = CameraOverrideOption.On;
				view = new View { companion = companion };
				views.Add(camera, view);
				companions.Add(companion);
			}

			var width = Mathf.Max(1, camera.pixelWidth);
			var height = Mathf.Max(1, camera.pixelHeight);
			if (view.target == null || view.target.width != width || view.target.height != height)
			{
				ReleaseTarget(view);
				view.target = new RenderTexture(width, height, 24, RenderTextureFormat.DefaultHDR)
				{
					name = name + " for " + camera.name,
					hideFlags = HideFlags.HideAndDontSave
				};
				view.target.Create();
			}

			// Settings copied from the camera; the pose sets position and rotation
			var companionCamera = view.companion;
			companionCamera.depth = camera.depth - 1;
			companionCamera.clearFlags = CameraClearFlags.Skybox;
			companionCamera.cullingMask = camera.cullingMask;
			companionCamera.allowHDR = true;
			companionCamera.allowMSAA = false;
			companionCamera.orthographic = camera.orthographic;
			companionCamera.orthographicSize = camera.orthographicSize;
			companionCamera.fieldOfView = camera.fieldOfView;
			companionCamera.aspect = camera.aspect;
			return view;
		}

		void ForgetDestroyedCameras()
		{
			List<Camera> destroyed = null;
			foreach (var camera in views.Keys)
			{
				if (camera == null)
					(destroyed ??= new List<Camera>()).Add(camera);
			}
			if (destroyed == null)
				return;
			foreach (var camera in destroyed)
			{
				Release(views[camera]);
				views.Remove(camera);
			}
		}

		void Release(View view)
		{
			ReleaseTarget(view);
			if (view.companion != null)
			{
				companions.Remove(view.companion);
				Destroy(view.companion.gameObject);
			}
		}

		static void ReleaseTarget(View view)
		{
			if (view.target == null)
				return;
			// A camera must not render into a released texture
			if (view.companion != null && view.companion.targetTexture == view.target)
				view.companion.targetTexture = null;
			view.target.Release();
			Destroy(view.target);
			view.target = null;
		}

		static void Destroy(UnityEngine.Object obj)
		{
			if (Application.isPlaying)
				UnityEngine.Object.Destroy(obj);
			else
				UnityEngine.Object.DestroyImmediate(obj);
		}
	}
}

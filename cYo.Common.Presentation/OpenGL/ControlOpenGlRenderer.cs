using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using cYo.Common.ComponentModel;
using cYo.Common.Drawing;
using OpenTK;
using OpenTK.Graphics;
using OpenTK.Graphics.OpenGL;
using OpenTK.Platform;
using OpenTK.Platform.Windows;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace cYo.Common.Presentation.OpenGL
{
	public class ControlOpenGlRenderer : DisposableObject, IControlRenderer, IBitmapRenderer, IDisposable, IHardwareRenderer
	{
		private TextureManager tm;

		private IWindowInfo windowInfo;
		private GraphicsContext graphicsContext;

		private bool isSoftwareRenderer;

		private ErrorCode errorCode;

		private int sceneCounter;

		private float opacity = 1f;

		private CompositingMode compositingMode;

		private RectangleF clip = Rectangle.Empty;

		private StencilMode stencilMode;

		private class AdjustedEntry
		{
			public Bitmap SourceBitmap;
			public RendererImage Source;
			public BitmapAdjustment Adjustment;
			public Bitmap Bitmap;
			public RendererImage Image;
		}

		// Adjusted copies of recent images. Two entries, because every copy of a big page is a full-size
		// bitmap in system memory (about 280 MB for 7000x10000) and a spread shows two pages.
		private const int AdjustedCacheSize = 2;

		private readonly List<AdjustedEntry> adjustedCache = new List<AdjustedEntry>();

		public int ColorBits { get; set; }
		public int AccumBits { get; set; }
		public int DepthBits { get; set; }
		public int StencilBits { get; set; }
		public bool AutoMakeCurrent { get; set; }
		public bool AutoSwapBuffers { get; set; }
		public bool AutoFinish { get; set; }
		public bool AutoReshape { get; set; }
		public ErrorCode ErrorCode => errorCode;
		public Size Size => Control.ClientRectangle.Size;
		public Control Control { get; private set; }
		public TextureManagerSettings Settings { get; private set; }
		public bool IsLocked => sceneCounter > 0;
		public bool HighQuality { get; set; }
		public Matrix Transform
		{
			get { return GetMatrix(modelView: true); }
			set
			{
				float[] array = new float[16];
				float[] elements = value.Elements;
				array[0] = elements[0];
				array[4] = elements[2];
				array[8] = 0f;
				array[12] = elements[4];
				array[1] = elements[1];
				array[5] = elements[3];
				array[9] = 0f;
				array[13] = elements[5];
				array[2] = 0f;
				array[6] = 0f;
				array[10] = 1f;
				array[14] = 0f;
				array[3] = 0f;
				array[7] = 0f;
				array[11] = 0f;
				array[15] = 1f;
				GL.LoadMatrix(array);
			}
		}
		public bool IsHardware => true;

		public float Opacity
		{
			get { return opacity; }
			set { opacity = value; }
		}

		public CompositingMode CompositingMode
		{
			get { return compositingMode; }
			set { compositingMode = value; }
		}

		public RectangleF Clip
		{
			get { return clip; }
			set
			{
				clip = value;
				if (clip.IsEmpty)
				{
					GL.Disable(EnableCap.ScissorTest);
					return;
				}
				int[] array = new int[4];
				GL.Enable(EnableCap.ScissorTest);
				using (Matrix matrix = GetMatrix(modelView: true))
				{
					using (Matrix matrix2 = GetMatrix(modelView: false))
					{
						PointF[] array2 = new PointF[4]
						{
							new PointF(clip.X, clip.Y),
							new PointF(clip.Right, clip.Y),
							new PointF(clip.Right, clip.Bottom),
							new PointF(clip.X, clip.Bottom)
						};
						matrix.TransformPoints(array2);
						matrix2.TransformPoints(array2);
						GL.GetInteger(GetPName.Viewport, array);
						Point point = new Point((int)((float)array[0] + (1f + array2[3].X) * (float)array[2] / 2f), (int)((float)array[1] + (1f + array2[3].Y) * (float)array[3] / 2f));
						Point point2 = new Point((int)((float)array[0] + (1f + array2[1].X) * (float)array[2] / 2f), (int)((float)array[1] + (1f + array2[1].Y) * (float)array[3] / 2f));
						// A negative size is GL_INVALID_VALUE (clip rectangle completely outside the window).
						GL.Scissor(point.X, point.Y, Math.Max(0, point2.X - point.X), Math.Max(0, point2.Y - point.Y));
					}
				}
			}
		}

		public bool IsSoftwareRenderer => isSoftwareRenderer;

		public StencilMode StencilMode
		{
			get
			{
				return stencilMode;
			}
			set
			{
				switch (value)
				{
					case StencilMode.WriteOne:
						GL.Enable(EnableCap.StencilTest);
						GL.StencilFunc(StencilFunction.Always, 1, 1);
						GL.StencilOp(StencilOp.Replace, StencilOp.Replace, StencilOp.Replace);
						break;
					case StencilMode.WriteNull:
						GL.Enable(EnableCap.StencilTest);
						GL.StencilFunc(StencilFunction.Always, 0, 0);
						GL.StencilOp(StencilOp.Replace, StencilOp.Replace, StencilOp.Replace);
						break;
					case StencilMode.TestNull:
						GL.Enable(EnableCap.StencilTest);
						GL.StencilFunc(StencilFunction.Equal, 0, 1);
						GL.StencilOp(StencilOp.Keep, StencilOp.Keep, StencilOp.Keep);
						break;
					case StencilMode.TestOne:
						GL.Enable(EnableCap.StencilTest);
						GL.StencilFunc(StencilFunction.Equal, 1, 1);
						GL.StencilOp(StencilOp.Keep, StencilOp.Keep, StencilOp.Keep);
						break;
					default:
						GL.Disable(EnableCap.StencilTest);
						break;
				}
				stencilMode = value;
			}
		}

		public bool OptimizedTextures
		{
			get { return tm.IsOptimizedTexture; }
			set { tm.IsOptimizedTexture = value; }
		}

		public bool EnableFilter
		{
			get { return tm.EnableFilter; }
			set { tm.EnableFilter = value; }
		}

		/// <summary>Debug aid: log every texture upload (see TextureManager.TraceUploads).</summary>
		public bool TraceUploads
		{
			get { return tm.TraceUploads; }
			set { tm.TraceUploads = value; }
		}

		/// <summary>
		/// Sharpness of filtered (mip mapped) images: 0 = neutral, negative = sharper (try -0.5 / -1).
		/// </summary>
		public float MipLodBias
		{
			get { return tm.MipLodBias; }
			set { tm.MipLodBias = value; }
		}

		/// <summary>
		/// Resamples with a Catmull-Rom bicubic shader (like the DirectX renderer's bicubic mode).
		/// Only has an effect together with EnableFilter. Falls back to the normal filter if the shader fails.
		/// </summary>
		public bool BicubicFilter
		{
			get { return tm.UseBicubicFilter; }
			set { tm.UseBicubicFilter = value; }
		}

		public BlendingOperation BlendingOperation { get; set; }
		public event EventHandler Paint;

		public ControlOpenGlRenderer(Control window, bool registerPaint, TextureManagerSettings settings)
		{
			ColorBits = 32;
			AutoReshape = true;
			// glFinish stalls the CPU until the GPU is done; SwapBuffers already paces the frames.
			AutoFinish = false;
			AutoSwapBuffers = true;
			AutoMakeCurrent = true;
			StencilBits = 1;
			SetStyle(window, ControlStyles.ResizeRedraw, enable: true);
			SetStyle(window, ControlStyles.OptimizedDoubleBuffer, enable: false);
			SetStyle(window, ControlStyles.AllPaintingInWmPaint, enable: true);
			SetStyle(window, ControlStyles.UserPaint, enable: true);
			Settings = settings;
			InitializeContexts(window);
			if (registerPaint)
			{
				window.Paint += window_Paint;
			}
			window.Disposed += window_Disposed;
			BlendingOperation = BlendingOperation.Blend;
			BicubicFilter = (bool)!settings?.OpenGlDisableBicubicFilter;
            MipLodBias = settings?.OpenGlMipLodBias ?? -1.0f;
            //TraceUploads = true;
            OnInitOpenGl();
		}

		protected override void Dispose(bool disposing)
		{
			if (Control != null)
			{
				Control.Paint -= window_Paint;
				Control.Disposed -= window_Disposed;
				Control = null;
			}
			while (adjustedCache.Count > 0)
			{
				DropAdjusted(adjustedCache.Count - 1);
			}
			if (tm != null)
			{
				// Only delete GL objects by number if our own context is current. Texture names are
				// per context; deleting them while another control's context is current would delete
				// that control's textures. Destroying the context releases ours anyway.
				tm.GlAvailable = graphicsContext != null && graphicsContext.IsCurrent;
				tm.Dispose();
				tm = null;
			}
			DestroyContexts();
		}

		/// <summary>
		/// Brightness/contrast/saturation etc. are applied on the CPU by CreateAdjustedBitmap. Doing that
		/// (and re-uploading the result) on every frame is what made adjusted images so slow, so the
		/// adjusted copy is kept for as long as the same image and the same adjustment are drawn.
		/// </summary>
		private RendererImage GetAdjustedImage(RendererImage image, BitmapAdjustment adjustment)
		{
			Bitmap sourceBitmap = image.Bitmap;
			for (int i = adjustedCache.Count - 1; i >= 0; i--)
			{
				if (!adjustedCache[i].Source.IsValid)
				{
					DropAdjusted(i);
				}
			}
			for (int i = 0; i < adjustedCache.Count; i++)
			{
				AdjustedEntry hit = adjustedCache[i];
				if (object.ReferenceEquals(hit.SourceBitmap, sourceBitmap) && hit.Adjustment == adjustment)
				{
					if (i != 0)
					{
						adjustedCache.RemoveAt(i);
						adjustedCache.Insert(0, hit);
					}
					return hit.Image;
				}
			}

			Bitmap adjusted = sourceBitmap.CreateAdjustedBitmap(adjustment, PixelFormat.Format32bppArgb, alwaysClone: true);
			AdjustedEntry entry = new AdjustedEntry
			{
				SourceBitmap = sourceBitmap,
				Source = image,
				Adjustment = adjustment,
				Bitmap = adjusted,
				Image = adjusted
			};
			adjustedCache.Insert(0, entry);
			while (adjustedCache.Count > AdjustedCacheSize)
			{
				DropAdjusted(adjustedCache.Count - 1);
			}
			return entry.Image;
		}

		private void DropAdjusted(int index)
		{
			AdjustedEntry entry = adjustedCache[index];
			adjustedCache.RemoveAt(index);
			// The textures made from it become invalid with the bitmap and are evicted by TextureManager.
			entry.Bitmap.Dispose();
		}

		public void MakeCurrent()
		{
			if (graphicsContext == null)
				throw new InvalidOperationException("GraphicsContext is not initialized.");
			graphicsContext.MakeCurrent(windowInfo);
		}

		public void SwapBuffers()
		{
			if (graphicsContext == null)
				throw new InvalidOperationException("GraphicsContext is not initialized.");
			graphicsContext.SwapBuffers();
		}

		public void Draw()
		{
			Control.Invalidate();
		}

		public void ReshapeFunc()
		{
			GL.Viewport(0, 0, Size.Width, Size.Height);
			GL.MatrixMode(MatrixMode.Projection);
			GL.LoadIdentity();
			GL.Ortho(0.0, Size.Width, Size.Height, 0.0, -1.0, 1.0);
			GL.MatrixMode(MatrixMode.Modelview);
			GL.LoadIdentity();
			if (tm != null)
			{
				tm.ViewBounds = new RectangleF(0f, 0f, Size.Width, Size.Height);
			}
		}

		private void InitializeContexts(Control window)
		{
			if (window == null)
				throw new ArgumentNullException("window", "No valid window handle");

			Control = window;
			if (Control.Handle == IntPtr.Zero)
				throw new InvalidOperationException("Window not created");

			windowInfo = Utilities.CreateWindowsWindowInfo(Control.Handle);

			GraphicsMode mode = new GraphicsMode(
				ColorBits,
				DepthBits,
				StencilBits,
				GraphicsMode.Default.Samples, // samples
				AccumBits,
				GraphicsMode.Default.Buffers, // buffers
				false // stereo
			);

			graphicsContext = new GraphicsContext(mode, windowInfo, 3, 0, GraphicsContextFlags.Default);
			graphicsContext.MakeCurrent(windowInfo);
			graphicsContext.LoadAll();

			// Cached capabilities belong to a context: forget those of any earlier one.
			OpenGlInfo.Reset();

			// Check renderer type ("GDI Generic" is Microsoft's GL 1.1 software fallback)
			string renderer = GL.GetString(StringName.Renderer);
			isSoftwareRenderer = renderer != null
				&& (renderer.IndexOf("software", StringComparison.InvariantCultureIgnoreCase) >= 0
					|| renderer.IndexOf("GDI Generic", StringComparison.InvariantCultureIgnoreCase) >= 0
					|| renderer.IndexOf("llvmpipe", StringComparison.InvariantCultureIgnoreCase) >= 0);
			if (OpenGlInfo.Version < 1.2f)
				isSoftwareRenderer = true;

			Settings.Validate();
			tm = new TextureManager
			{
				Settings = Settings
			};
		}

		public void DestroyContexts()
		{
			if (graphicsContext != null)
			{
				graphicsContext.Dispose();
				graphicsContext = null;
			}
			windowInfo = null;
		}

		private static void SetStyle(Control window, ControlStyles styles, bool enable)
		{
			typeof(Control).GetMethod("SetStyle", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(window, new object[2]
			{
				styles,
				enable
			});
		}

		private void PaintFrame()
		{
			if (BeginScene(null))
			{
				OnPaint();
				EndScene();
			}
		}

		private void SetDefaultBlending()
		{
			if (CompositingMode == CompositingMode.SourceOver)
			{
				GL.Enable(EnableCap.Blend);
				BlendingOperation blendingOperation = BlendingOperation;
				if (blendingOperation == BlendingOperation.Blend || blendingOperation != BlendingOperation.Multiply)
				{
					GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
				}
				else
				{
					GL.BlendFuncSeparate(BlendingFactorSrc.DstColor, BlendingFactorDest.Zero, BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha);
				}
			}
		}

		/// <summary>
		/// Replaces glPushAttrib/glPopAttrib (deprecated, and slow on several drivers): remember the one
		/// piece of state the draw calls need to put back.
		/// </summary>
		private bool BeginBlending()
		{
			bool wasEnabled = GL.IsEnabled(EnableCap.Blend);
			SetDefaultBlending();
			return wasEnabled;
		}

		private static void EndBlending(bool wasEnabled)
		{
			if (!wasEnabled)
			{
				GL.Disable(EnableCap.Blend);
			}
		}

		private static Matrix GetMatrix(bool modelView)
		{
			float[] array = new float[16];
			GL.GetFloat(modelView ? GetPName.ModelviewMatrix : GetPName.ProjectionMatrix, array);
			return new Matrix(array[0], array[1], array[4], array[5], array[12], array[13]);
		}

		private void window_Disposed(object sender, EventArgs e)
		{
			Dispose();
		}

		private void window_Paint(object sender, PaintEventArgs e)
		{
			PaintFrame();
		}

		protected virtual void OnPaint()
		{
			if (this.Paint != null)
			{
				this.Paint(this, EventArgs.Empty);
			}
		}

		protected virtual void OnInitOpenGl()
		{
			GL.Disable(EnableCap.DepthTest);
			GL.ShadeModel(ShadingModel.Flat);
		}

		public bool BeginScene(Graphics gr)
		{
			if (sceneCounter == 0)
			{
				if (graphicsContext == null)
				{
					return false;
				}
				if (AutoMakeCurrent)
				{
					MakeCurrent();
				}
				if (AutoReshape)
				{
					ReshapeFunc();
				}
				// A scissor box left over from the last frame would also limit glClear.
				GL.Disable(EnableCap.ScissorTest);
				clip = RectangleF.Empty;
				Clear(Control.BackColor);
			}
			sceneCounter++;
			return true;
		}

		public void EndScene()
		{
			if (sceneCounter == 0)
			{
				return;
			}
			if (sceneCounter == 1)
			{
				if (AutoFinish)
				{
					GL.Finish();
				}
				if (AutoSwapBuffers)
				{
					SwapBuffers();
				}
				errorCode = GL.GetError();
			}
			sceneCounter--;
		}

		public void Clear(Color color)
		{
			GL.ClearColor((float)(int)color.R / 255f, (float)(int)color.G / 255f, (float)(int)color.B / 255f, (float)(int)color.A / 255f);
			GL.Clear(ClearBufferMask.ColorBufferBit);
		}

		public void DrawImage(RendererImage image, RectangleF dest, RectangleF src, BitmapAdjustment ajustment, float opacity)
		{
			opacity *= Opacity;
			bool blendWasEnabled = BeginBlending();
			if (ajustment.IsEmpty)
			{
				tm.DrawImage(image, dest, src, opacity);
			}
			else
			{
				tm.DrawImage(GetAdjustedImage(image, ajustment), dest, src, opacity);
			}
			EndBlending(blendWasEnabled);
		}

		public void FillRectangle(RectangleF bounds, Color color)
		{
			color = Color.FromArgb((int)(255f * opacity), color);
			if (color.A >= 5)
			{
				bool blendWasEnabled = BeginBlending();
				GL.Color4(color.R, color.G, color.B, color.A);
				GL.Rect(bounds.X, bounds.Y, bounds.Right, bounds.Bottom);
				GL.Color4(1f, 1f, 1f, 1f);
				EndBlending(blendWasEnabled);
			}
		}

		public void DrawLine(IEnumerable<PointF> points, Color color, float width)
		{
			color = Color.FromArgb((int)(255f * opacity), color);
			if (color.A < 5)
			{
				return;
			}
			bool blendWasEnabled = BeginBlending();
			GL.LineWidth(width);
			GL.Color4(color.R, color.G, color.B, color.A);
			GL.Begin(PrimitiveType.LineStrip);
			foreach (PointF point in points)
			{
				GL.Vertex2(point.X, point.Y);
			}
			GL.End();
			GL.LineWidth(1f);
			GL.Color4(1f, 1f, 1f, 1f);
			EndBlending(blendWasEnabled);
		}

		public bool IsVisible(RectangleF bounds)
		{
			return true;
		}

		public IDisposable SaveState()
		{
			GL.PushMatrix();
			return new Disposer(GL.PopMatrix);
		}

		public void TranslateTransform(float dx, float dy)
		{
			GL.Translate(dx, dy, 0f);
		}

		public void ScaleTransform(float dx, float dy)
		{
			GL.Scale(dx, dy, 1f);
		}

		public void RotateTransform(float angel)
		{
			GL.Rotate(angel, 0f, 0f, 1f);
		}

		public void DrawBlurredImage(RendererImage image, RectangleF dest, RectangleF src, float blur)
		{
			DrawImage(image, dest, src, BitmapAdjustment.Empty, opacity);
		}

		public unsafe Bitmap GetFramebuffer(Rectangle rc, bool flip)
		{
			Bitmap bitmap = new Bitmap(rc.Width, rc.Height, PixelFormat.Format32bppArgb);
			BitmapData bitmapData = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
			try
			{
				GL.ReadPixels(rc.X, rc.Y, rc.Width, rc.Height, OpenTK.Graphics.OpenGL.PixelFormat.Bgra, PixelType.UnsignedByte, bitmapData.Scan0);
				if (flip)
				{
					IntPtr scan = bitmapData.Scan0;
					int num = bitmapData.Stride / 4;
					int num2 = bitmap.Height / 2;
					uint* ptr = (uint*)(void*)scan;
					uint* ptr2 = ptr + num * (rc.Height - 1);
					for (int i = 0; i < num2; i++)
					{
						for (int j = 0; j < num; j++)
						{
							uint num3 = ptr[j];
							ptr[j] = ptr2[j];
							ptr2[j] = num3;
						}
						ptr += num;
						ptr2 -= num;
					}
				}
			}
			finally
			{
				bitmap.UnlockBits(bitmapData);
			}
			return bitmap;
		}

		public void ClearStencil()
		{
			GL.ClearStencil(0);
			GL.Clear(ClearBufferMask.StencilBufferBit);
		}

		public static void SetProcessMemorySize(int size)
		{
			using Process currentProcess = Process.GetCurrentProcess();
			currentProcess.MinWorkingSet = IntPtr.Zero;
			currentProcess.MaxWorkingSet = (IntPtr)size;
		}
	}
}
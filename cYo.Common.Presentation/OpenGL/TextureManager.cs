using cYo.Common.Collections;
using cYo.Common.ComponentModel;
using cYo.Common.Drawing;
using cYo.Common.Threading;
using OpenTK.Graphics.OpenGL;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;

namespace cYo.Common.Presentation.OpenGL
{
	public class TextureManager : DisposableObject
	{
		// Filter currently set on the GL texture object, so glTexParameter is only called on a change.
		private enum AppliedFilter
		{
			Unset,
			Nearest,
			Linear,
			Mipmapped
		}

		private enum BindOutcome
		{
			Ok,
			Invalid,   // the image was disposed or is empty: not a GL problem
			Failed     // the upload failed (out of memory, unsupported size, driver error)
		}

		private class TextureElement : DisposableObject
		{
			private readonly int part;

			private readonly TextureManager manager;

			private readonly int[] name = new int[1];

			private readonly RendererImage bitmap;

			private long memory;

			private Size textureTileGlSize;

			private bool canMipmap;

			private bool hasMipmaps;

			private bool hasFailed;

			private int retryAfter;

			private AppliedFilter appliedFilter;

			private float appliedLodBias;

			public int Name => name[0];

			public RendererImage Bitmap => bitmap;

			public long Memory => memory;

			public bool HasMipmaps => hasMipmaps;

			public Rectangle TextureTileBounds => GetTexturePartBounds(Bitmap, part, clamp: true);

			public Size TextureTileGlSize => textureTileGlSize;

			public long EstimatedBytes
			{
				get
				{
					Rectangle r = TextureTileBounds;
					return (long)r.Width * r.Height * 4L;
				}
			}

			public RectangleF TextureTileCoord
			{
				get
				{
					RectangleF rectangleF = TextureTileBounds;
					Size size = TextureTileGlSize;
					return new RectangleF(0f, 0f, rectangleF.Width / (float)size.Width, rectangleF.Height / (float)size.Height);
				}
			}

			public TextureElement(TextureManager manager, RendererImage bitmap, int part)
			{
				this.manager = manager;
				this.bitmap = bitmap;
				this.part = part;
			}

			protected override void Dispose(bool disposing)
			{
				Destroy();
				base.Dispose(disposing);
			}

			public void ResetFailure()
			{
				hasFailed = false;
			}

			public BindOutcome Bind()
			{
				using (ItemMonitor.Lock(Bitmap))
				{
					if (!IsValid(Bitmap))
					{
						return BindOutcome.Invalid;
					}
					if (Name != 0)
					{
						GL.BindTexture(TextureTarget.Texture2D, Name);
						return BindOutcome.Ok;
					}
					// A tile that just failed is not retried every frame: that would repeat an
					// expensive upload (and evictions) sixty times a second.
					if (hasFailed && unchecked(Environment.TickCount - retryAfter) < 0)
					{
						return BindOutcome.Failed;
					}
					System.Drawing.Bitmap source = Bitmap.Bitmap;
					using (ItemMonitor.Lock(source))
					{
						try
						{
							Stopwatch timer = Stopwatch.StartNew();
							Upload(source);
							timer.Stop();
							manager.RecordUpload(part, textureTileGlSize, memory, timer.ElapsedMilliseconds);
							hasFailed = false;
							return BindOutcome.Ok;
						}
						catch (Exception)
						{
							Destroy();
							hasFailed = true;
							retryAfter = Environment.TickCount + 3000;
							return BindOutcome.Failed;
						}
					}
				}
			}

			private void Upload(System.Drawing.Bitmap source)
			{
				GL.GenTextures(1, name);
				GL.BindTexture(TextureTarget.Texture2D, Name);
				GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
				GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
				// Plain linear until proven otherwise; ApplyFilter() picks the real filter on every draw.
				GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
				GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
				appliedFilter = AppliedFilter.Linear;
				appliedLodBias = 0f;
				hasMipmaps = false;

				Rectangle texturePartBounds = GetTexturePartBounds(bitmap, part, !manager.Settings.IsSquareTextures);
				textureTileGlSize = texturePartBounds.Size;
				// Direct mode: GL reads the tile straight out of the bitmap (row stride), no 64 MB copy per tile.
				using (FastBitmapLock fastBitmapLock = new FastBitmapLock(source, texturePartBounds, false, true))
				{
					if (!fastBitmapLock.IsValid)
					{
						// Without this, TexImage2D(null) would "succeed" and leave an uninitialized texture.
						throw new InvalidOperationException("The bitmap could not be locked.");
					}
					long imagePixels = (long)bitmap.Width * bitmap.Height;
					long tilePixels = (long)texturePartBounds.Width * texturePartBounds.Height;

					// Sized formats: with the unsized GL_RGBA a driver is free to pick a low precision format.
					PixelInternalFormat internalformat = PixelInternalFormat.Rgba8;
					memory = tilePixels * 4;
					canMipmap = true;
					if (manager.Settings.IsTextureCompression)
					{
						internalformat = PixelInternalFormat.CompressedRgba;
						memory = tilePixels * 2;
						canMipmap = false;   // generic compressed formats are not reliably mip-mappable
					}
					if (manager.Settings.IsBigTexturesAs16Bit && imagePixels > 800000)
					{
						internalformat = PixelInternalFormat.Rgb5;
						memory = tilePixels * 2;
						canMipmap = false;
					}
					if (manager.Settings.IsBigTexturesAs24Bit && imagePixels > 800000)
					{
						internalformat = PixelInternalFormat.Rgb8;
						memory = tilePixels * 3;
						canMipmap = true;
					}

					// Drain errors left behind by earlier calls, so the check below reports
					// what this upload did and nothing else.
					OpenGlInfo.ClearErrors();
					PixelFormat sourceFormat = fastBitmapLock.BytesPerPixel == 3 ? PixelFormat.Bgr : PixelFormat.Bgra;
					if (fastBitmapLock.IsDirect)
					{
						GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
						GL.PixelStore(PixelStoreParameter.UnpackRowLength, fastBitmapLock.RowLengthPixels);
					}
					try
					{
						GL.TexImage2D(TextureTarget.Texture2D, 0, internalformat, fastBitmapLock.Width, fastBitmapLock.Height, 0, sourceFormat, PixelType.UnsignedByte, fastBitmapLock.Data);
					}
					finally
					{
						if (fastBitmapLock.IsDirect)
						{
							GL.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
						}
					}

					ErrorCode uploadError = GL.GetError();
					if (uploadError != ErrorCode.NoError)
					{
						// Out of video memory, size above GL_MAX_TEXTURE_SIZE, or a format the driver
						// rejected. The texture is unusable.
						throw new InvalidOperationException("TexImage2D failed with error " + uploadError);
					}
				}
			}

			/// <summary>
			/// Builds the mip chain on first need (the texture must be bound). Mip maps only help when an
			/// image is drawn smaller than its real size, so tiles that are only ever drawn at 100% or
			/// zoomed in never pay for them.
			/// </summary>
			public bool EnsureMipmaps()
			{
				if (hasMipmaps)
					return true;
				if (!canMipmap || manager.mipMappingDisabled || !OpenGlInfo.SupportsGenerateMipmap || Name == 0)
					return false;

				OpenGlInfo.ClearErrors();
				GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
				if (GL.GetError() != ErrorCode.NoError)
				{
					// Keep the valid base level and stop trying for the rest of the session.
					manager.mipMappingDisabled = true;
					return false;
				}
				hasMipmaps = true;
				memory += memory / 3;

				if (manager.Settings.IsAnisotropicFilter && OpenGlInfo.SupportsAnisotopricFilter)
				{
					float max = OpenGlInfo.MaxAnisotropy;
					if (max > 1f)
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxAnisotropy, Math.Min(max, 16f));
				}
				return true;
			}

			/// <summary>
			/// Sets min/mag filter from the manager's current switches. Called after every bind,
			/// so toggling EnableFilter or IsOptimizedTexture works without flushing the cache.
			/// </summary>
			public void ApplyFilter()
			{
				AppliedFilter wanted;
				if (manager.IsOptimizedTexture)
					wanted = AppliedFilter.Nearest;
				else if (hasMipmaps && manager.EnableFilter)
					wanted = AppliedFilter.Mipmapped;
				else
					wanted = AppliedFilter.Linear;

				// Negative bias = sharper mip level, positive = softer. The default texture bias is 0.
				if (hasMipmaps && appliedLodBias != manager.activeLodBias)
				{
					GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureLodBias, manager.activeLodBias);
					appliedLodBias = manager.activeLodBias;
				}

				if (wanted == appliedFilter)
					return;

				switch (wanted)
				{
					case AppliedFilter.Nearest:
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
						break;
					case AppliedFilter.Mipmapped:
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
						break;
					default:
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
						break;
				}
				appliedFilter = wanted;
			}

			public void Destroy()
			{
				if (Name != 0)
				{
					// When the owning context is gone or not current, deleting by number would hit a
					// texture of a different context (names are per context). Destroying the context frees them.
					if (manager.GlAvailable)
					{
						try
						{
							GL.DeleteTextures(1, name);
						}
						catch (Exception)
						{
						}
					}
					name[0] = 0;
					memory = 0;
					hasMipmaps = false;
					appliedFilter = AppliedFilter.Unset;
					appliedLodBias = 0f;
				}
			}

			private Rectangle GetTexturePartBounds(RendererImage bmp, int part, bool clamp)
			{
				if (!IsValid(bmp))
				{
					return Rectangle.Empty;
				}
				return GetPartBounds(bmp.Size, part, manager.Settings.MinTextureTileSize, manager.EffectiveTileSize, clamp);
			}

			public static Rectangle GetPartBounds(Size fullSize, int part, int minPartSize, int maxPartSize, bool clamp)
			{
				Size gridSize = GetGridSize(fullSize, maxPartSize);
				if (gridSize.IsEmpty)
				{
					return Rectangle.Empty;
				}
				int num = part % gridSize.Width;
				int num2 = part / gridSize.Width;
				Rectangle result = new Rectangle(num * maxPartSize, num2 * maxPartSize, maxPartSize, maxPartSize);
				int num3 = ((result.Right > fullSize.Width) ? (fullSize.Width - result.X) : result.Width);
				int num4 = ((result.Bottom > fullSize.Height) ? (fullSize.Height - result.Y) : result.Height);
				if (clamp)
				{
					result.Width = num3;
					result.Height = num4;
				}
				else
				{
					result.Width = NearestSquare(maxPartSize, Math.Max(num3, minPartSize));
					result.Height = NearestSquare(maxPartSize, Math.Max(num4, minPartSize));
				}
				return result;
			}

			public override bool Equals(object obj)
			{
				TextureElement textureElement = obj as TextureElement;
				if (textureElement != null && part == textureElement.part)
				{
					return object.Equals(Bitmap, textureElement.Bitmap);
				}
				return false;
			}

			public override int GetHashCode()
			{
				return part;
			}

			public static bool IsValid(RendererImage bmp)
			{
				using (ItemMonitor.Lock(bmp))
				{
					try
					{
						return bmp != null && bmp.IsValid && bmp.Width != 0 && bmp.Height != 0;
					}
					catch
					{
						return false;
					}
				}
			}

			public static int NearestSquare(int value, int target)
			{
				int result = value;
				while (value > target)
				{
					result = value;
					value >>= 1;
				}
				return result;
			}

			public static Size GetGridSize(Size fullSize, int partSize)
			{
				return new Size((fullSize.Width - 1) / partSize + 1, (fullSize.Height - 1) / partSize + 1);
			}

			public static Size GetTextureGridSize(RendererImage bmp, int partSize)
			{
				if (!IsValid(bmp))
				{
					return Size.Empty;
				}
				return GetGridSize(bmp.Size, partSize);
			}
		}

		// Catmull-Rom bicubic built from 9 bilinear fetches. It samples an explicit mip level, so a large
		// reduction is first brought down by the (cheap) mip chain and then interpolated bicubically.
		// GLSL 1.30 is the first version with textureLod; fixed function built-ins (gl_TexCoord, gl_Color)
		// still work because the context is a compatibility context.
		private const string BicubicFragmentShader = @"#version 130
uniform sampler2D tex;
uniform vec2 texSize;
uniform float lod;

void main()
{
    vec2 levelSize = max(floor(texSize / exp2(lod)), vec2(1.0));
    vec2 samplePos = gl_TexCoord[0].xy * levelSize;
    vec2 texPos1 = floor(samplePos - 0.5) + 0.5;
    vec2 f = samplePos - texPos1;

    vec2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    vec2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    vec2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    vec2 w3 = f * f * (-0.5 + 0.5 * f);
    vec2 w12 = w1 + w2;
    vec2 offset12 = w2 / w12;

    vec2 p0 = (texPos1 - 1.0) / levelSize;
    vec2 p3 = (texPos1 + 2.0) / levelSize;
    vec2 p12 = (texPos1 + offset12) / levelSize;

    vec4 c = vec4(0.0);
    c += textureLod(tex, vec2(p0.x,  p0.y),  lod) * w0.x  * w0.y;
    c += textureLod(tex, vec2(p12.x, p0.y),  lod) * w12.x * w0.y;
    c += textureLod(tex, vec2(p3.x,  p0.y),  lod) * w3.x  * w0.y;
    c += textureLod(tex, vec2(p0.x,  p12.y), lod) * w0.x  * w12.y;
    c += textureLod(tex, vec2(p12.x, p12.y), lod) * w12.x * w12.y;
    c += textureLod(tex, vec2(p3.x,  p12.y), lod) * w3.x  * w12.y;
    c += textureLod(tex, vec2(p0.x,  p3.y),  lod) * w0.x  * w3.y;
    c += textureLod(tex, vec2(p12.x, p3.y),  lod) * w12.x * w3.y;
    c += textureLod(tex, vec2(p3.x,  p3.y),  lod) * w3.x  * w3.y;

    gl_FragColor = clamp(c, 0.0, 1.0) * gl_Color;
}
";

		private readonly LinkedList<TextureElement> textures = new LinkedList<TextureElement>();

		private readonly float[] modelview = new float[16];

		private bool mipMappingDisabled;

		private float activeLodBias;

		/// <summary>
		/// Shifts which mip level is chosen when an image is drawn smaller than 100%. 0 is neutral;
		/// try -0.5 or -1 if filtered images look too soft (more detail, some aliasing). Not used while
		/// the bicubic shader is active, which picks a whole mip level itself.
		/// </summary>
		public float MipLodBias { get; set; }

		/// <summary>Number of tile uploads since this manager was created.</summary>
		public long UploadCount { get; private set; }

		/// <summary>Bytes uploaded since this manager was created.</summary>
		public long UploadedBytes { get; private set; }

		/// <summary>Milliseconds spent inside texture uploads.</summary>
		public long UploadMilliseconds { get; private set; }

		/// <summary>
		/// Writes every tile upload to the debugger output. Scroll an image with it on: if uploads keep
		/// appearing for tiles that were already shown, textures are not being reused between frames.
		/// </summary>
		public bool TraceUploads { get; set; }

		private void RecordUpload(int part, Size size, long bytes, long milliseconds)
		{
			UploadCount++;
			UploadedBytes += bytes;
			UploadMilliseconds += milliseconds;
			if (TraceUploads)
				Debug.WriteLine(string.Format("GL upload: tile {0} {1}x{2} {3:0.0} MB {4} ms (cache {5} tiles, {6:0} MB)",
					part, size.Width, size.Height, bytes / 1048576.0, milliseconds, textures.Count, GetTotalMemory() / 1048576.0));
		}

		/// <summary>
		/// The configured budget, capped to 60% of dedicated video memory when the driver reports it.
		/// The setting is derived from installed system RAM, which says nothing about the GPU.
		/// </summary>
		private long MemoryBudget
		{
			get
			{
				long budget = (long)Settings.MaxTextureMemoryMB * 1024L * 1024L;
				int video = OpenGlInfo.VideoMemoryMB;
				if (video > 0)
					budget = Math.Min(budget, (long)video * 1024L * 1024L * 6L / 10L);
				return budget;
			}
		}

		private int bicubicProgram;

		private int bicubicTexLocation;

		private int bicubicSizeLocation;

		private int bicubicLodLocation;

		private bool bicubicUnavailable;

		public TextureManagerSettings Settings
		{
			get;
			set;
		}

		public bool IsOptimizedTexture
		{
			get;
			set;
		}

		/// <summary>
		/// Smooth scaling. Textures get mip maps on demand (only when drawn smaller than 100%).
		/// </summary>
		public bool EnableFilter
		{
			get;
			set;
		}

		/// <summary>
		/// Optional: resample with a Catmull-Rom bicubic fragment shader instead of the fixed function
		/// (tri)linear filter. Only used together with EnableFilter. Falls back silently when the shader
		/// does not compile.
		/// </summary>
		public bool UseBicubicFilter
		{
			get;
			set;
		}

		/// <summary>
		/// Visible area in the coordinates the modelview matrix produces (window pixels). Tiles outside
		/// of it are not uploaded at all. Empty means no culling.
		/// </summary>
		public RectangleF ViewBounds
		{
			get;
			set;
		}

		/// <summary>
		/// False when the owning GL context is gone or not current. Textures are then not deleted by
		/// number, since that could delete textures of another context.
		/// </summary>
		public bool GlAvailable
		{
			get;
			set;
		} = true;

		/// <summary>
		/// Tile size actually used: never above what the GPU accepts, whatever the settings say.
		/// </summary>
		private int EffectiveTileSize
		{
			get
			{
				int size = Settings.MaxTextureTileSize;
				int max = OpenGlInfo.MaxTextureSize;
				if (max > 0 && size > max)
					size = max;
				return Math.Max(size, Math.Max(Settings.MinTextureTileSize, 1));
			}
		}

		/// <summary>
		/// Turns mip mapping off for the rest of this session (the user's settings are left alone).
		/// </summary>
		public void DisableMipMapping()
		{
			mipMappingDisabled = true;
		}

		protected override void Dispose(bool disposing)
		{
			if (bicubicProgram != 0 && GlAvailable)
			{
				try
				{
					GL.DeleteProgram(bicubicProgram);
				}
				catch (Exception)
				{
				}
			}
			bicubicProgram = 0;
			textures.Dispose();
			base.Dispose(disposing);
		}

		/// <summary>
		/// Evicts least recently used textures. Run once per image drawn, not once per tile.
		/// Textures of the image being drawn are never evicted by it, otherwise an image bigger than
		/// the budget would be thrown out and re-uploaded on every frame.
		/// </summary>
		private void CleanUp(RendererImage keep)
		{
			long maxMemory = MemoryBudget;
			long totalMemory = GetTotalMemory();
			int texturesCount = textures.Count;
			LinkedListNode<TextureElement> node = textures.Last;
			while (node != null)
			{
				LinkedListNode<TextureElement> current = node;
				TextureElement value = current.Value;
				node = node.Previous;

				bool dead = value.Bitmap == null || !value.Bitmap.IsValid;
				bool overBudget = totalMemory > maxMemory || texturesCount > Settings.MaxTextureCount;
				bool protectedElement = keep != null && object.Equals(value.Bitmap, keep);
				if (dead || (overBudget && !protectedElement))
				{
					long memory = value.Memory;
					value.Dispose();
					textures.Remove(current);
					totalMemory -= memory;
					texturesCount--;
				}
			}
		}

		/// <summary>
		/// Frees at least the given number of bytes from other images, oldest first.
		/// </summary>
		private bool Evict(RendererImage keep, long bytesWanted)
		{
			long freed = 0;
			LinkedListNode<TextureElement> node = textures.Last;
			while (node != null && freed < bytesWanted)
			{
				LinkedListNode<TextureElement> current = node;
				TextureElement value = current.Value;
				node = node.Previous;
				if (value.Name == 0 || (keep != null && object.Equals(value.Bitmap, keep)))
					continue;
				freed += value.Memory;
				value.Dispose();
				textures.Remove(current);
			}
			return freed > 0;
		}

		private long GetTotalMemory()
		{
			long total = 0;
			foreach (TextureElement element in textures)
				total += element.Memory;
			return total;
		}

		private TextureElement GetTextureElement(RendererImage bmp, int part)
		{
			TextureElement textureElement = new TextureElement(this, bmp, part);
			LinkedListNode<TextureElement> linkedListNode = textures.Find(textureElement);
			if (linkedListNode == null)
			{
				textures.AddFirst(textureElement);
				return textureElement;
			}
			textureElement.Dispose();
			textures.Remove(linkedListNode);
			textures.AddFirst(linkedListNode);
			return linkedListNode.Value;
		}

		private TextureElement BindTexturePart(RendererImage bmp, int n)
		{
			TextureElement textureElement = GetTextureElement(bmp, n);
			BindOutcome outcome = textureElement.Bind();
			if (outcome == BindOutcome.Ok)
				return textureElement;
			if (outcome == BindOutcome.Invalid)
				return null;

			// The upload failed. Make room by dropping other images (never the one being drawn)
			// and try once more. The old code emptied the whole cache here, one texture per frame.
			if (Evict(bmp, textureElement.EstimatedBytes * 2))
			{
				textureElement.ResetFailure();
				if (textureElement.Bind() == BindOutcome.Ok)
					return textureElement;
			}
			return null;
		}

		private bool EnsureBicubicProgram()
		{
			if (bicubicProgram != 0)
				return true;
			if (bicubicUnavailable)
				return false;
			if (!OpenGlInfo.SupportsBicubicShader)
			{
				bicubicUnavailable = true;
				return false;
			}

			int shader = 0;
			int program = 0;
			try
			{
				OpenGlInfo.ClearErrors();
				shader = GL.CreateShader(ShaderType.FragmentShader);
				GL.ShaderSource(shader, BicubicFragmentShader);
				GL.CompileShader(shader);
				int status;
				GL.GetShader(shader, ShaderParameter.CompileStatus, out status);
				if (status == 0)
					throw new InvalidOperationException(GL.GetShaderInfoLog(shader));

				program = GL.CreateProgram();
				GL.AttachShader(program, shader);
				GL.LinkProgram(program);
				GL.GetProgram(program, GetProgramParameterName.LinkStatus, out status);
				if (status == 0)
					throw new InvalidOperationException(GL.GetProgramInfoLog(program));

				bicubicTexLocation = GL.GetUniformLocation(program, "tex");
				bicubicSizeLocation = GL.GetUniformLocation(program, "texSize");
				bicubicLodLocation = GL.GetUniformLocation(program, "lod");
				bicubicProgram = program;
				program = 0;
				return true;
			}
			catch (Exception ex)
			{
				Debug.WriteLine("Bicubic shader unavailable: " + ex.Message);
				bicubicUnavailable = true;
				return false;
			}
			finally
			{
				if (shader != 0)
					GL.DeleteShader(shader);
				if (program != 0)
					GL.DeleteProgram(program);
			}
		}

		private static bool IsOnScreen(float[] m, RectangleF r, RectangleF view)
		{
			float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
			for (int i = 0; i < 4; i++)
			{
				float x = (i & 1) == 0 ? r.Left : r.Right;
				float y = (i & 2) == 0 ? r.Top : r.Bottom;
				float tx = m[0] * x + m[4] * y + m[12];
				float ty = m[1] * x + m[5] * y + m[13];
				if (tx < minX) minX = tx;
				if (tx > maxX) maxX = tx;
				if (ty < minY) minY = ty;
				if (ty > maxY) maxY = ty;
			}
			return maxX >= view.Left && minX <= view.Right && maxY >= view.Top && minY <= view.Bottom;
		}

		public void DrawImage(RendererImage image, RectangleF dest, RectangleF src, float opacity)
		{
			if (opacity < 0.05f || src.Width <= 0f || src.Height <= 0f)
			{
				return;
			}
			int tileSize = EffectiveTileSize;
			Size textureGridSize = TextureElement.GetTextureGridSize(image, tileSize);
			if (textureGridSize.IsEmpty)
			{
				return;
			}

			CleanUp(image);

			bool programActive = false;
			GL.PushMatrix();
			try
			{
				GL.Enable(EnableCap.Texture2D);
				GL.TexEnv(TextureEnvTarget.TextureEnv, TextureEnvParameter.TextureEnvMode, (int)TextureEnvMode.Modulate);
				GL.Color4(1f, 1f, 1f, opacity);
				GL.Translate(dest.X, dest.Y, 0f);
				GL.Scale(dest.Width / src.Width, dest.Height / src.Height, 1f);

				// From here on the modelview matrix maps source pixels to window pixels.
				GL.GetFloat(GetPName.ModelviewMatrix, modelview);
				float scaleX = (float)Math.Sqrt(modelview[0] * modelview[0] + modelview[1] * modelview[1]);
				float scaleY = (float)Math.Sqrt(modelview[4] * modelview[4] + modelview[5] * modelview[5]);
				float scale = Math.Min(scaleX, scaleY);

				bool filtering = EnableFilter && !IsOptimizedTexture;
				bool wantMipmaps = filtering && Settings.IsMipMapFilter && !mipMappingDisabled && scale > 0f && scale < 1f;
				float lod = (scale > 0f && scale < 1f) ? (float)Math.Log(1.0 / scale, 2.0) : 0f;

				bool useBicubic = filtering && Settings.IsBicubicFilter && Math.Abs(scale - 1f) > 0.002f && EnsureBicubicProgram();
				activeLodBias = useBicubic ? 0f : MipLodBias;
				// The shader needs a whole mip level: its tap grid must match that level's size exactly.
				// The level at or above the target size is used and the rest (< 2x) is done bicubically.
				float shaderLod = (float)Math.Floor(lod);
				if (useBicubic)
				{
					GL.UseProgram(bicubicProgram);
					programActive = true;
					GL.Uniform1(bicubicTexLocation, 0);
				}

				RectangleF view = ViewBounds;
				bool cull = !view.IsEmpty;
				if (cull)
					view.Inflate(2f, 2f);

				for (int i = 0; i < textureGridSize.Height; i++)
				{
					for (int j = 0; j < textureGridSize.Width; j++)
					{
						int part = i * textureGridSize.Width + j;

						// Decide visibility from plain geometry BEFORE touching OpenGL. The old code bound
						// (= uploaded) every tile of the image first and only then found out it was not visible.
						RectangleF a = TextureElement.GetPartBounds(image.Size, part, Settings.MinTextureTileSize, tileSize, clamp: true);
						RectangleF rectangleF = RectangleF.Intersect(a, src);
						if (rectangleF.IsEmpty)
						{
							continue;
						}
						rectangleF.X -= src.X;
						rectangleF.Y -= src.Y;
						if (cull && !IsOnScreen(modelview, rectangleF, view))
						{
							continue;
						}

						TextureElement textureElement = BindTexturePart(image, part);
						if (textureElement == null)
						{
							continue;
						}
						if (wantMipmaps)
						{
							textureElement.EnsureMipmaps();
						}
						textureElement.ApplyFilter();
						if (programActive)
						{
							Size glSize = textureElement.TextureTileGlSize;
							GL.Uniform2(bicubicSizeLocation, (float)glSize.Width, (float)glSize.Height);
							GL.Uniform1(bicubicLodLocation, textureElement.HasMipmaps ? shaderLod : 0f);
						}

						RectangleF textureTileCoord = textureElement.TextureTileCoord;
						RectangleF intersect = RectangleF.Intersect(a, src);
						RectangleF rectangleF2 = new RectangleF(
							textureTileCoord.X + textureTileCoord.Width * (intersect.X - a.X) / a.Width,
							textureTileCoord.Y + textureTileCoord.Height * (intersect.Y - a.Y) / a.Height,
							textureTileCoord.Width * intersect.Width / a.Width,
							textureTileCoord.Height * intersect.Height / a.Height);

						GL.Begin(PrimitiveType.Quads);
						GL.TexCoord2(rectangleF2.Left, rectangleF2.Top);
						GL.Vertex2(rectangleF.Left, rectangleF.Top);
						GL.TexCoord2(rectangleF2.Right, rectangleF2.Top);
						GL.Vertex2(rectangleF.Right, rectangleF.Top);
						GL.TexCoord2(rectangleF2.Right, rectangleF2.Bottom);
						GL.Vertex2(rectangleF.Right, rectangleF.Bottom);
						GL.TexCoord2(rectangleF2.Left, rectangleF2.Bottom);
						GL.Vertex2(rectangleF.Left, rectangleF.Bottom);
						GL.End();
					}
				}
			}
			finally
			{
				if (programActive)
				{
					GL.UseProgram(0);
				}
				// Replaces glPushAttrib/glPopAttrib: put back what this method changed.
				GL.Disable(EnableCap.Texture2D);
				GL.Color4(1f, 1f, 1f, 1f);
				GL.PopMatrix();
			}
		}
	}
}
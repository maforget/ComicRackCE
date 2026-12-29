using OpenTK.Graphics.OpenGL;
using System;
using System.Collections.Generic;

namespace cYo.Common.Presentation.OpenGL
{
	public static class OpenGlInfo
	{
		private static int maxTextureSize;

		private static float version;

		private static float maxAnisotropy = -1f;

		private static int videoMemoryMB = -1;

		private static bool? supportsAnisotropicFilter;

		private static bool? supportsNonPower2Textures;

		private static bool? supportsTextureCompression;

		private static bool? supportsGenerateMipmap;

		private static bool? supportsBicubicShaders;


		private static HashSet<string> extensions;

		public static int MaxTextureSize
		{
			get
			{
				if (maxTextureSize == 0)
				{
					maxTextureSize = GL.GetInteger(GetPName.MaxTextureSize);
				}
				return maxTextureSize;
			}
		}

		public static float Version
		{
			get
			{
				if (version == 0f)
				{
					try
					{
						// "4.6.0 NVIDIA 546.33", "3.3.0 - Build 31.0.101.2111", "1.1.0" ...
						string text = GL.GetString(StringName.Version).Trim();
						int i = 0;
						while (i < text.Length && !char.IsDigit(text[i]))
							i++;
						int dot = text.IndexOf('.', i);
						int major = int.Parse(text.Substring(i, dot - i));
						int k = dot + 1;
						while (k < text.Length && char.IsDigit(text[k]))
							k++;
						int minor = int.Parse(text.Substring(dot + 1, k - dot - 1));
						version = major + minor / 10f;
					}
					catch
					{
						version = 1f;
					}
				}
				return version;
			}
		}

		/// <summary>GLSL version as an integer: 130 = 1.30, 460 = 4.60. 0 when unknown.</summary>
		private static int GlslVersion
		{
			get
			{
				try
				{
					// "1.30 - Intel Build 10.18", "4.60 NVIDIA", "3.30"
					string text = GL.GetString(StringName.ShadingLanguageVersion);
					int i = 0;
					while (i < text.Length && !char.IsDigit(text[i]))
						i++;
					int dot = text.IndexOf('.', i);
					int major = int.Parse(text.Substring(i, dot - i));
					int k = dot + 1;
					while (k < text.Length && char.IsDigit(text[k]))
						k++;
					string minorText = text.Substring(dot + 1, k - dot - 1).PadRight(2, '0');
					return major * 100 + int.Parse(minorText.Substring(0, 2));
				}
				catch
				{
					return 0;
				}
			}
		}

		public static bool SupportsAnisotopricFilter
		{
			get
			{
				if (!supportsAnisotropicFilter.HasValue)
				{
					supportsAnisotropicFilter = IsSupported("texture_filter_anisotropic");
				}
				return supportsAnisotropicFilter.Value;
			}
		}

		/// <summary>
		/// Highest anisotropy level the driver accepts (1 when unsupported).
		/// Cached, so it is not queried again for every texture.
		/// </summary>
		public static float MaxAnisotropy
		{
			get
			{
				if (maxAnisotropy < 0f)
				{
					maxAnisotropy = 1f;
					if (SupportsAnisotopricFilter)
					{
						try
						{
							ClearErrors();
							float[] value = new float[1];
							GL.GetFloat(GetPName.MaxTextureMaxAnisotropy, value);
							if (GL.GetError() == ErrorCode.NoError && value[0] >= 1f)
								maxAnisotropy = value[0];
						}
						catch
						{
						}
					}
				}
				return maxAnisotropy;
			}
		}

		/// <summary>
		/// Dedicated video memory in MB, or 0 when the driver does not tell (Intel, for one, shares system memory).
		/// Uses GL_NVX_gpu_memory_info (NVIDIA) or GL_ATI_meminfo (AMD, reports the free texture pool).
		/// </summary>
		public static int VideoMemoryMB
		{
			get
			{
				if (videoMemoryMB < 0)
				{
					videoMemoryMB = 0;
					try
					{
						ClearErrors();
						if (IsSupported("gpu_memory_info"))
						{
							int kb;
							GL.GetInteger((GetPName)0x9047, out kb);   // GPU_MEMORY_INFO_DEDICATED_VIDMEM_NVX
							if (GL.GetError() == ErrorCode.NoError && kb > 0)
								videoMemoryMB = kb / 1024;
						}
						else if (IsSupported("meminfo"))
						{
							int[] value = new int[4];
							GL.GetInteger((GetPName)0x87FB, value);    // TEXTURE_FREE_MEMORY_ATI
							if (GL.GetError() == ErrorCode.NoError && value[0] > 0)
								videoMemoryMB = value[0] / 1024;
						}
					}
					catch
					{
					}
					ClearErrors();
				}
				return videoMemoryMB;
			}
		}

		public static bool SupportsNonPower2Textures
		{
			get
			{
				if (!supportsNonPower2Textures.HasValue)
				{
					supportsNonPower2Textures = Version >= 2f || IsSupported("texture_non_power_of_two");
				}
				return supportsNonPower2Textures.Value;
			}
		}

		public static bool SupportsTextureCompression
		{
			get
			{
				if (!supportsTextureCompression.HasValue)
				{
					supportsTextureCompression = IsSupported("texture_compression");
				}
				return supportsTextureCompression.Value;
			}
		}

		/// <summary>
		/// True when glGenerateMipmap(EXT) can be used. This replaces the deprecated
		/// GL_GENERATE_MIPMAP (SGIS) texture parameter, which modern drivers only emulate.
		/// </summary>
		public static bool SupportsGenerateMipmap
		{
			get
			{
				if (!supportsGenerateMipmap.HasValue)
				{
					supportsGenerateMipmap = Version >= 3f || IsSupported("framebuffer_object");
				}
				return supportsGenerateMipmap.Value;
			}
		}

		/// <summary>
		/// True when the bicubic fragment shader can be used: it needs GLSL 1.30 (OpenGL 3.0+) for textureLod.
		/// </summary>
		public static bool SupportsBicubicShader
		{
			get
			{
				if (!supportsBicubicShaders.HasValue)
				{
					supportsBicubicShaders = Version >= 3f && GlslVersion >= 130;
				}
				return supportsBicubicShaders.Value;
			}
		}

		/// <summary>
		/// Clears all cached capabilities. Must be called whenever a new rendering context
		/// becomes current, since the values belong to the context (and possibly to a
		/// different GPU on hybrid graphics machines).
		/// </summary>
		public static void Reset()
		{
			maxTextureSize = 0;
			version = 0f;
			maxAnisotropy = -1f;
			videoMemoryMB = -1;
			extensions = null;
			supportsAnisotropicFilter = null;
			supportsNonPower2Textures = null;
			supportsTextureCompression = null;
			supportsGenerateMipmap = null;
			supportsBicubicShaders = null;
		}

		/// <summary>
		/// Throws away errors that are still queued, so the next glGetError reports only
		/// what the next call did. Bounded, because a broken driver can return errors forever.
		/// </summary>
		public static void ClearErrors()
		{
			try
			{
				for (int i = 0; i < 16 && GL.GetError() != ErrorCode.NoError; i++)
				{
				}
			}
			catch
			{
			}
		}

		/// <summary>
		/// Reads the extension list the modern way (glGetStringi). The old single string
		/// query (GL_EXTENSIONS) is an error on core profile contexts, so it is only the fallback.
		/// </summary>
		private static HashSet<string> GetExtensions()
		{
			if (extensions != null)
				return extensions;

			HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				ClearErrors();
				int count = GL.GetInteger(GetPName.NumExtensions);
				if (GL.GetError() == ErrorCode.NoError && count > 0)
				{
					for (int i = 0; i < count; i++)
					{
						string name = GL.GetString(StringNameIndexed.Extensions, i);
						if (!string.IsNullOrEmpty(name))
							set.Add(name);
					}
				}
				else
				{
					string all = GL.GetString(StringName.Extensions);
					if (!string.IsNullOrEmpty(all))
					{
						foreach (string name in all.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
							set.Add(name);
					}
				}
				ClearErrors();
			}
			catch
			{
			}

			// Do not cache an empty list: it usually means no context was current yet.
			if (set.Count > 0)
				extensions = set;
			return set;
		}

		/// <summary>
		/// Checks an extension by its suffix, so the ARB/EXT/vendor prefix does not matter.
		/// The old code asked for names like "ARB_texture_non_power_of_two", which never
		/// matched, because drivers report "GL_ARB_texture_non_power_of_two".
		/// </summary>
		private static bool IsSupported(string suffix)
		{
			try
			{
				foreach (string name in GetExtensions())
				{
					if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
						return true;
				}
				return false;
			}
			catch
			{
				return false;
			}
		}
	}
}
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using cYo.Common.ComponentModel;

namespace cYo.Common.Drawing
{
	/// <summary>
	/// Gives access to a rectangle of a bitmap.
	///
	/// Default mode: Data is a tightly packed 32 bit BGRA buffer of Width x Height pixels (a copy, unless the
	/// rectangle is a whole 32 bit bitmap). If the rectangle is bigger than the bitmap, the rest is filled
	/// with the nearest edge pixels.
	///
	/// Direct mode (allowDirect): when the rectangle lies inside a 32 or 24 bit bitmap, Data points straight into
	/// the bitmap memory and nothing is copied. Rows are Stride bytes apart, so the consumer has to honour
	/// Stride / RowLengthPixels / BytesPerPixel (for OpenGL: GL_UNPACK_ROW_LENGTH).
	///
	/// Check IsValid: failures are not thrown, they leave Data at IntPtr.Zero.
	/// </summary>
	public sealed class FastBitmapLock : DisposableObject
	{
		[DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
		private static extern void MoveMemory(IntPtr destination, IntPtr source, UIntPtr length);

		private Bitmap bitmap;

		private BitmapData bitmapData;

		private bool bitmapOwned;

		private IntPtr data = IntPtr.Zero;

		private bool dataOwned;

		private int size;

		private int width;

		private int height;

		private int stride;

		private int rowLengthPixels;

		private int bytesPerPixel = 4;

		private bool isDirect;

		public IntPtr Data => data;

		public int Size => size;

		public int Width => width;

		public int Height => height;

		public bool IsValid => data != IntPtr.Zero;

		/// <summary>True when Data points into the bitmap itself (rows are Stride bytes apart).</summary>
		public bool IsDirect => isDirect;

		/// <summary>Bytes between the start of two rows of Data.</summary>
		public int Stride => stride;

		/// <summary>4 (BGRA), or 3 (BGR) in direct mode on a 24 bit bitmap.</summary>
		public int BytesPerPixel => bytesPerPixel;

		/// <summary>Row length in pixels, as OpenGL's GL_UNPACK_ROW_LENGTH wants it (with an alignment of 4).</summary>
		public int RowLengthPixels => rowLengthPixels;

		public FastBitmapLock(Bitmap bmp, Rectangle rc)
			: this(bmp, rc, allowWrite: false, allowDirect: false)
		{
		}

		public FastBitmapLock(Bitmap bmp, Rectangle rc, bool allowWrite)
			: this(bmp, rc, allowWrite, allowDirect: false)
		{
		}

		public FastBitmapLock(Bitmap bmp, Rectangle rc, bool allowWrite, bool allowDirect)
		{
			try
			{
				Lock(bmp, rc, allowWrite, allowDirect);
			}
			catch (Exception)
			{
				// Same contract as before: a failure shows up as Data == IntPtr.Zero.
				ReleaseData();
			}
		}

		private void Lock(Bitmap bmp, Rectangle rc, bool allowWrite, bool allowDirect)
		{
			if (bmp == null || rc.Width <= 0 || rc.Height <= 0 || rc.X < 0 || rc.Y < 0 || rc.X >= bmp.Width || rc.Y >= bmp.Height)
			{
				return;
			}
			long packedSize = (long)rc.Width * rc.Height * 4L;
			if (packedSize > int.MaxValue)
			{
				return;
			}
			width = rc.Width;
			height = rc.Height;
			size = (int)packedSize;
			stride = width * 4;
			rowLengthPixels = width;

			bitmap = bmp;
			PixelFormat format = bmp.PixelFormat;
			if (format != PixelFormat.Format32bppArgb && format != PixelFormat.Format24bppRgb)
			{
				// Anything else (indexed, 32bppPArgb, 48bpp ...): convert just the rectangle.
				bitmap = bmp.CreateCopy(rc, PixelFormat.Format32bppArgb);
				bitmapOwned = true;
				rc.Location = Point.Empty;
			}

			bitmapData = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), allowWrite ? ImageLockMode.ReadWrite : ImageLockMode.ReadOnly, bitmap.PixelFormat);
			IntPtr scan = bitmapData.Scan0;
			int sourceStride = bitmapData.Stride;
			int sourceBytes = bitmap.PixelFormat == PixelFormat.Format24bppRgb ? 3 : 4;
			bool inside = rc.Right <= bitmap.Width && rc.Bottom <= bitmap.Height;

			// A whole 32 bit bitmap is already a packed buffer.
			if (inside && sourceBytes == 4 && sourceStride == width * 4 && rc.Location.IsEmpty && rc.Size == bitmap.Size)
			{
				data = scan;
				return;
			}

			// Direct mode: hand out a pointer into the bitmap, the caller reads it with a row stride.
			// 24 bit rows are padded to 4 bytes, which is what OpenGL's default unpack alignment expects as well.
			if (allowDirect && inside && sourceStride > 0 && (sourceBytes == 4 || sourceStride == (bitmap.Width * 3 + 3) / 4 * 4))
			{
				data = Offset(scan, (long)rc.Y * sourceStride + (long)rc.X * sourceBytes);
				isDirect = true;
				bytesPerPixel = sourceBytes;
				stride = sourceStride;
				rowLengthPixels = sourceBytes == 4 ? sourceStride / 4 : bitmap.Width;
				size = (int)Math.Min(int.MaxValue, (long)sourceStride * (height - 1) + (long)width * sourceBytes);
				return;
			}

			// Copy into a packed 32 bit buffer.
			data = Marshal.AllocHGlobal(size);
			dataOwned = true;
			try
			{
				CopyPixels(scan, sourceStride, sourceBytes, rc);
			}
			finally
			{
				// The copy is independent of the bitmap, so release the lock early.
				BitmapData locked = bitmapData;
				bitmapData = null;
				bitmap.UnlockBits(locked);
			}
		}

		private void CopyPixels(IntPtr scan, int sourceStride, int sourceBytes, Rectangle rc)
		{
			int validWidth = Math.Min(width, bitmap.Width - rc.X);
			int validHeight = Math.Min(height, bitmap.Height - rc.Y);
			int destStride = width * 4;

			if (sourceBytes == 4)
			{
				UIntPtr rowBytes = new UIntPtr((uint)(validWidth * 4));
				for (int y = 0; y < validHeight; y++)
				{
					MoveMemory(Offset(data, (long)y * destStride), Offset(scan, (long)(rc.Y + y) * sourceStride + (long)rc.X * 4), rowBytes);
				}
			}
			else
			{
				// 24 bit -> 32 bit, one row at a time.
				byte[] sourceRow = new byte[validWidth * 3];
				int[] destRow = new int[validWidth];
				int opaque = unchecked((int)0xFF000000);
				for (int y = 0; y < validHeight; y++)
				{
					Marshal.Copy(Offset(scan, (long)(rc.Y + y) * sourceStride + (long)rc.X * 3), sourceRow, 0, sourceRow.Length);
					for (int x = 0, i = 0; x < validWidth; x++, i += 3)
					{
						destRow[x] = opaque | sourceRow[i] | (sourceRow[i + 1] << 8) | (sourceRow[i + 2] << 16);
					}
					Marshal.Copy(destRow, 0, Offset(data, (long)y * destStride), validWidth);
				}
			}

			// Rectangle sticks out of the bitmap: repeat the edge pixels (what clamp-to-edge would do),
			// instead of leaving uninitialized memory behind.
			if (validWidth < width)
			{
				int[] fill = new int[width - validWidth];
				for (int y = 0; y < validHeight; y++)
				{
					IntPtr row = Offset(data, (long)y * destStride);
					int last = Marshal.ReadInt32(row, (validWidth - 1) * 4);
					for (int i = 0; i < fill.Length; i++)
					{
						fill[i] = last;
					}
					Marshal.Copy(fill, 0, Offset(row, (long)validWidth * 4), fill.Length);
				}
			}
			if (validHeight < height)
			{
				IntPtr lastRow = Offset(data, (long)(validHeight - 1) * destStride);
				UIntPtr rowBytes = new UIntPtr((uint)destStride);
				for (int y = validHeight; y < height; y++)
				{
					MoveMemory(Offset(data, (long)y * destStride), lastRow, rowBytes);
				}
			}
		}

		private static IntPtr Offset(IntPtr pointer, long bytes)
		{
			return new IntPtr(pointer.ToInt64() + bytes);
		}

		private void ReleaseData()
		{
			if (dataOwned && data != IntPtr.Zero)
			{
				Marshal.FreeHGlobal(data);
			}
			dataOwned = false;
			data = IntPtr.Zero;
		}

		protected override void Dispose(bool disposing)
		{
			ReleaseData();
			if (bitmapData != null && bitmap != null)
			{
				bitmap.UnlockBits(bitmapData);
				bitmapData = null;
			}
			if (bitmapOwned && bitmap != null)
			{
				bitmap.Dispose();
			}
			bitmap = null;
			base.Dispose(disposing);
		}
	}
}
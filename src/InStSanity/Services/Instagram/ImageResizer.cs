using InStSanity.Services.Images;
using Microsoft.Maui.Storage;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace InStSanity.Services.Instagram;

/// <summary>
/// Scales a fetched image payload down for grid thumbnails, using the Windows imaging
/// stack (no extra packages). Returns null when no resize is needed or possible — the
/// caller then serves the original payload unchanged.
/// </summary>
internal static class ImageResizer
{
	const string OldPhotoTextureAssetPath = "wwwroot/old-photo-damage-texture.png";
	static readonly object OldPhotoTextureGate = new();
	static Task<PhotoImageDamageTexture?>? _oldPhotoTextureTask;

	public static async Task<byte[]?> TryResizeAsync(byte[] payload, int targetWidth)
	{
		if (payload.Length < 32 || targetWidth < 16)
		{
			return null;
		}

		try
		{
			using var inStream = new InMemoryRandomAccessStream();
			using (var writer = new DataWriter(inStream.GetOutputStreamAt(0)))
			{
				writer.WriteBytes(payload);
				await writer.StoreAsync();
			}

			inStream.Seek(0);
			var decoder = await BitmapDecoder.CreateAsync(inStream);
			if (decoder.PixelWidth <= targetWidth)
			{
				return null; // already small enough
			}

			var scale = (double)targetWidth / decoder.PixelWidth;
			var targetHeight = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scale));
			var transform = new BitmapTransform
			{
				ScaledWidth = (uint)targetWidth,
				ScaledHeight = targetHeight,
				InterpolationMode = BitmapInterpolationMode.Fant,
			};

			using var software = await decoder.GetSoftwareBitmapAsync(
				BitmapPixelFormat.Bgra8,
				BitmapAlphaMode.Premultiplied,
				transform,
				ExifOrientationMode.RespectExifOrientation,
				ColorManagementMode.DoNotColorManage);

			// Keep PNG when the source is PNG (alpha); everything else becomes JPEG.
			var isPng = payload[1] == (byte)'P' && payload[2] == (byte)'N' && payload[3] == (byte)'G';
			using var outStream = new InMemoryRandomAccessStream();
			var encoder = await BitmapEncoder.CreateAsync(
				isPng ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId,
				outStream);
			encoder.SetSoftwareBitmap(software);
			await encoder.FlushAsync();

			outStream.Seek(0);
			using var reader = new DataReader(outStream.GetInputStreamAt(0));
			await reader.LoadAsync((uint)outStream.Size);
			var bytes = new byte[reader.UnconsumedBufferLength];
			reader.ReadBytes(bytes);
			return bytes.Length > 0 ? bytes : null;
		}
		catch
		{
			// Undecodable payload (or codec missing): the original bytes are still fine.
			return null;
		}
	}

	public static async Task<ImageResizeResult?> TryResizeToMaxSideAsync(
		byte[] payload,
		int maxSide,
		string originalExtension,
		bool upscale,
		PhotoImageAdjustments? requestedAdjustments = null)
	{
		if (payload.Length < 32 || maxSide < 16)
		{
			return null;
		}

		var adjustments = requestedAdjustments ?? new PhotoImageAdjustments();
		if (adjustments.HasGeometry)
		{
			return await TryResizeWithGeometryAsync(payload, maxSide, originalExtension, upscale, adjustments).ConfigureAwait(false);
		}

		try
		{
			using var inStream = new InMemoryRandomAccessStream();
			using (var writer = new DataWriter(inStream.GetOutputStreamAt(0)))
			{
				writer.WriteBytes(payload);
				await writer.StoreAsync();
			}

			inStream.Seek(0);
			BitmapDecoder decoder;
			try
			{
				decoder = await BitmapDecoder.CreateAsync(inStream);
			}
			catch when (!adjustments.HasEdits)
			{
				// If decoder metadata cannot be read, preserve the original bytes instead of
				// failing a no-edit copy. Decoded inputs use the shared pixel pipeline below.
				return new ImageResizeResult(payload, originalExtension, WasResized: false, WasEdited: false);
			}

			var largestSide = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
			var targetSide = (uint)maxSide;
			var wasResized = largestSide > targetSide || (largestSide < targetSide && upscale);
			if (!wasResized && !adjustments.HasEdits)
			{
				return new ImageResizeResult(payload, originalExtension, WasResized: false, WasEdited: false);
			}

			var scale = wasResized ? (double)maxSide / largestSide : 1.0;
			var targetWidth = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * scale));
			var targetHeight = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scale));
			var transform = new BitmapTransform
			{
				ScaledWidth = targetWidth,
				ScaledHeight = targetHeight,
				InterpolationMode = BitmapInterpolationMode.Fant,
			};

			var isPng = payload.Length >= 8 && payload[0] == 0x89 &&
				payload[1] == (byte)'P' && payload[2] == (byte)'N' && payload[3] == (byte)'G';
			using var outStream = new InMemoryRandomAccessStream();
			var encoder = await BitmapEncoder.CreateAsync(
				isPng ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId,
				outStream);

			if (adjustments.HasEdits && (long)targetWidth * targetHeight > PhotoImageAdjustmentProcessor.MaxAdjustedPixelCount)
			{
				throw new PhotoImageTooLargeException();
			}

			// Use the same BGRA pixel pipeline for normal resizing and adjustment exports.
			// The SoftwareBitmap convenience path can fail for inputs that the adjusted
			// GetPixelDataAsync path handles successfully.
			var pixelData = await decoder.GetPixelDataAsync(
				BitmapPixelFormat.Bgra8,
				BitmapAlphaMode.Straight,
				transform,
				ExifOrientationMode.RespectExifOrientation,
				ColorManagementMode.DoNotColorManage);
			var pixels = pixelData.DetachPixelData();
			if (adjustments.HasEdits)
			{
				var oldPhotoTexture = adjustments.OldPhoto > 0
					? await GetOldPhotoTextureAsync().ConfigureAwait(false)
					: null;
				PhotoImageAdjustmentProcessor.Apply(
					pixels,
					checked((int)targetWidth),
					checked((int)targetHeight),
					adjustments,
					payload,
					oldPhotoTexture);
			}

			encoder.SetPixelData(
				BitmapPixelFormat.Bgra8,
				isPng ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore,
				targetWidth,
				targetHeight,
				Math.Max(1, decoder.DpiX),
				Math.Max(1, decoder.DpiY),
				pixels);

			await encoder.FlushAsync();
			outStream.Seek(0);
			using var reader = new DataReader(outStream.GetInputStreamAt(0));
			await reader.LoadAsync((uint)outStream.Size);
			var bytes = new byte[reader.UnconsumedBufferLength];
			reader.ReadBytes(bytes);
			return bytes.Length > 0
				? new ImageResizeResult(bytes, isPng ? ".png" : ".jpg", WasResized: wasResized, WasEdited: adjustments.HasEdits)
				: null;
		}
		catch (PhotoImageTooLargeException)
		{
			throw;
		}
		catch
		{
			// Conversion failures are reported by the batch service; never write a damaged image.
			return null;
		}
	}


	static async Task<ImageResizeResult?> TryResizeWithGeometryAsync(
		byte[] payload,
		int maxSide,
		string originalExtension,
		bool upscale,
		PhotoImageAdjustments adjustments)
	{
		try
		{
			using var inStream = new InMemoryRandomAccessStream();
			using (var writer = new DataWriter(inStream.GetOutputStreamAt(0)))
			{
				writer.WriteBytes(payload);
				await writer.StoreAsync();
			}

			inStream.Seek(0);
			var decoder = await BitmapDecoder.CreateAsync(inStream);
			var orientedWidth = decoder.OrientedPixelWidth > 0 ? decoder.OrientedPixelWidth : decoder.PixelWidth;
			var orientedHeight = decoder.OrientedPixelHeight > 0 ? decoder.OrientedPixelHeight : decoder.PixelHeight;
			var orientedPixels = (long)orientedWidth * orientedHeight;
			if (orientedPixels <= 0)
			{
				return null;
			}

			var decodeScale = orientedPixels > PhotoImageAdjustmentProcessor.MaxAdjustedPixelCount
				? Math.Sqrt((double)PhotoImageAdjustmentProcessor.MaxAdjustedPixelCount / orientedPixels)
				: 1.0;
			var scaledWidth = (uint)Math.Max(1, Math.Round(orientedWidth * decodeScale));
			var scaledHeight = (uint)Math.Max(1, Math.Round(orientedHeight * decodeScale));
			var transform = new BitmapTransform
			{
				ScaledWidth = scaledWidth,
				ScaledHeight = scaledHeight,
				InterpolationMode = BitmapInterpolationMode.Fant,
			};
			var pixelData = await decoder.GetPixelDataAsync(
				BitmapPixelFormat.Bgra8,
				BitmapAlphaMode.Straight,
				transform,
				ExifOrientationMode.RespectExifOrientation,
				ColorManagementMode.DoNotColorManage);
			var pixels = pixelData.DetachPixelData();
			int sourceWidth, sourceHeight;
			if ((long)pixels.Length == (long)scaledWidth * scaledHeight * 4)
			{
				sourceWidth = (int)scaledWidth;
				sourceHeight = (int)scaledHeight;
			}
			else if ((long)pixels.Length == (long)scaledHeight * scaledWidth * 4)
			{
				sourceWidth = (int)scaledHeight;
				sourceHeight = (int)scaledWidth;
			}
			else
			{
				return null;
			}

			var transformed = ApplyPhotoGeometry(
				pixels,
				sourceWidth,
				sourceHeight,
				adjustments,
				out var transformedWidth,
				out var transformedHeight);
			var largestSide = Math.Max(transformedWidth, transformedHeight);
			var wasResized = largestSide > maxSide || (largestSide < maxSide && upscale);
			var outputWidth = transformedWidth;
			var outputHeight = transformedHeight;
			var outputPixels = transformed;
			if (wasResized)
			{
				var scale = (double)maxSide / largestSide;
				outputWidth = Math.Max(1, (int)Math.Round(transformedWidth * scale));
				outputHeight = Math.Max(1, (int)Math.Round(transformedHeight * scale));
				outputPixels = ResizeBgraBilinear(transformed, transformedWidth, transformedHeight, outputWidth, outputHeight);
			}

			if ((long)outputWidth * outputHeight > PhotoImageAdjustmentProcessor.MaxAdjustedPixelCount)
			{
				throw new PhotoImageTooLargeException();
			}

			if (adjustments.HasPixelEdits)
			{
				var oldPhotoTexture = adjustments.OldPhoto > 0
					? await GetOldPhotoTextureAsync().ConfigureAwait(false)
					: null;
				PhotoImageAdjustmentProcessor.Apply(
					outputPixels,
					outputWidth,
					outputHeight,
					adjustments,
					payload,
					oldPhotoTexture);
			}

			var isPng = payload.Length >= 8 && payload[0] == 0x89 &&
				payload[1] == (byte)'P' && payload[2] == (byte)'N' && payload[3] == (byte)'G';
			using var outStream = new InMemoryRandomAccessStream();
			var encoder = await BitmapEncoder.CreateAsync(
				isPng ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId,
				outStream);
			encoder.SetPixelData(
				BitmapPixelFormat.Bgra8,
				isPng ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore,
				(uint)outputWidth,
				(uint)outputHeight,
				Math.Max(1, decoder.DpiX),
				Math.Max(1, decoder.DpiY),
				outputPixels);
			await encoder.FlushAsync();
			outStream.Seek(0);
			using var reader = new DataReader(outStream.GetInputStreamAt(0));
			await reader.LoadAsync((uint)outStream.Size);
			var bytes = new byte[reader.UnconsumedBufferLength];
			reader.ReadBytes(bytes);
			return bytes.Length > 0
				? new ImageResizeResult(bytes, isPng ? ".png" : ".jpg", WasResized: wasResized, WasEdited: adjustments.HasEdits)
				: null;
		}
		catch (PhotoImageTooLargeException)
		{
			throw;
		}
		catch
		{
			return null;
		}
	}

	static byte[] ApplyPhotoGeometry(
		byte[] pixels,
		int width,
		int height,
		PhotoImageAdjustments adjustments,
		out int outputWidth,
		out int outputHeight)
	{
		var current = pixels;
		var currentWidth = width;
		var currentHeight = height;
		var rotation = ((((adjustments.Rotate % 360) + 360) % 360) / 90) * 90;
		for (var step = 0; step < rotation / 90; step++)
		{
			current = RotateBgraClockwise(current, currentWidth, currentHeight);
			(currentWidth, currentHeight) = (currentHeight, currentWidth);
		}

		if (adjustments.FlipH)
		{
			current = FlipBgraHorizontal(current, currentWidth, currentHeight);
		}

		if (adjustments.FlipV)
		{
			current = FlipBgraVertical(current, currentWidth, currentHeight);
		}

		if (Math.Abs(adjustments.Straighten) > 0.0001)
		{
			current = StraightenBgra(current, currentWidth, currentHeight, adjustments.Straighten, out var straightenedWidth, out var straightenedHeight);
			currentWidth = straightenedWidth;
			currentHeight = straightenedHeight;
		}

		var x = Math.Clamp(adjustments.CropX, 0, 1);
		var y = Math.Clamp(adjustments.CropY, 0, 1);
		var cropWidthRatio = Math.Clamp(adjustments.CropW, 0.01, 1);
		var cropHeightRatio = Math.Clamp(adjustments.CropH, 0.01, 1);
		if (x + cropWidthRatio > 1)
		{
			cropWidthRatio = Math.Max(0.01, 1 - x);
		}

		if (y + cropHeightRatio > 1)
		{
			cropHeightRatio = Math.Max(0.01, 1 - y);
		}

		var left = Math.Clamp((int)Math.Round(x * currentWidth), 0, currentWidth - 1);
		var top = Math.Clamp((int)Math.Round(y * currentHeight), 0, currentHeight - 1);
		var right = Math.Clamp((int)Math.Round((x + cropWidthRatio) * currentWidth), left + 1, currentWidth);
		var bottom = Math.Clamp((int)Math.Round((y + cropHeightRatio) * currentHeight), top + 1, currentHeight);
		var croppedWidth = right - left;
		var croppedHeight = bottom - top;
		if (left == 0 && top == 0 && croppedWidth == currentWidth && croppedHeight == currentHeight)
		{
			outputWidth = currentWidth;
			outputHeight = currentHeight;
			return current;
		}

		var cropped = new byte[checked(croppedWidth * croppedHeight * 4)];
		var rowBytes = checked(croppedWidth * 4);
		for (var row = 0; row < croppedHeight; row++)
		{
			System.Buffer.BlockCopy(current, checked(((top + row) * currentWidth + left) * 4), cropped, row * rowBytes, rowBytes);
		}

		outputWidth = croppedWidth;
		outputHeight = croppedHeight;
		return cropped;
	}

	static byte[] RotateBgraClockwise(byte[] pixels, int width, int height)
	{
		var rotated = new byte[pixels.Length];
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				var destinationX = height - 1 - y;
				var destinationY = x;
				System.Buffer.BlockCopy(pixels, (y * width + x) * 4, rotated, (destinationY * height + destinationX) * 4, 4);
			}
		}

		return rotated;
	}

	static byte[] FlipBgraHorizontal(byte[] pixels, int width, int height)
	{
		var flipped = new byte[pixels.Length];
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				System.Buffer.BlockCopy(pixels, (y * width + x) * 4, flipped, (y * width + (width - 1 - x)) * 4, 4);
			}
		}

		return flipped;
	}

	static byte[] FlipBgraVertical(byte[] pixels, int width, int height)
	{
		var flipped = new byte[pixels.Length];
		var rowBytes = width * 4;
		for (var y = 0; y < height; y++)
		{
			System.Buffer.BlockCopy(pixels, y * rowBytes, flipped, (height - 1 - y) * rowBytes, rowBytes);
		}

		return flipped;
	}

	static byte[] StraightenBgra(byte[] pixels, int width, int height, double degrees, out int outputWidth, out int outputHeight)
	{
		var radians = degrees * Math.PI / 180.0;
		var absoluteCosine = Math.Abs(Math.Cos(radians));
		var absoluteSine = Math.Abs(Math.Sin(radians));
		var scale = Math.Min(
			width / (width * absoluteCosine + height * absoluteSine),
			height / (width * absoluteSine + height * absoluteCosine));
		outputWidth = Math.Max(1, (int)Math.Round(width * scale));
		outputHeight = Math.Max(1, (int)Math.Round(height * scale));
		var output = new byte[checked(outputWidth * outputHeight * 4)];
		var cosine = Math.Cos(radians);
		var sine = Math.Sin(radians);
		var centerX = outputWidth / 2.0;
		var centerY = outputHeight / 2.0;
		var sourceCenterX = (width - 1) / 2.0;
		var sourceCenterY = (height - 1) / 2.0;
		for (var y = 0; y < outputHeight; y++)
		{
			var dy = (y + 0.5 - centerY) / scale;
			for (var x = 0; x < outputWidth; x++)
			{
				var dx = (x + 0.5 - centerX) / scale;
				var sourceX = dx * cosine + dy * sine + sourceCenterX;
				var sourceY = -dx * sine + dy * cosine + sourceCenterY;
				SampleBgraBilinear(pixels, width, height, sourceX, sourceY, output, (y * outputWidth + x) * 4);
			}
		}

		return output;
	}

	static byte[] ResizeBgraBilinear(byte[] pixels, int width, int height, int targetWidth, int targetHeight)
	{
		if (width == targetWidth && height == targetHeight)
		{
			return pixels;
		}

		var output = new byte[checked(targetWidth * targetHeight * 4)];
		var scaleX = (double)width / targetWidth;
		var scaleY = (double)height / targetHeight;
		for (var y = 0; y < targetHeight; y++)
		{
			var sourceY = (y + 0.5) * scaleY - 0.5;
			for (var x = 0; x < targetWidth; x++)
			{
				var sourceX = (x + 0.5) * scaleX - 0.5;
				SampleBgraBilinear(pixels, width, height, sourceX, sourceY, output, (y * targetWidth + x) * 4);
			}
		}

		return output;
	}

	static void SampleBgraBilinear(byte[] source, int width, int height, double x, double y, byte[] destination, int outputOffset)
	{
		var x0 = (int)Math.Floor(x);
		var y0 = (int)Math.Floor(y);
		var fractionX = x - x0;
		var fractionY = y - y0;
		var x1 = x0 + 1;
		var y1 = y0 + 1;
		x0 = Math.Clamp(x0, 0, width - 1);
		x1 = Math.Clamp(x1, 0, width - 1);
		y0 = Math.Clamp(y0, 0, height - 1);
		y1 = Math.Clamp(y1, 0, height - 1);
		var offset00 = (y0 * width + x0) * 4;
		var offset10 = (y0 * width + x1) * 4;
		var offset01 = (y1 * width + x0) * 4;
		var offset11 = (y1 * width + x1) * 4;
		var weight00 = (1 - fractionX) * (1 - fractionY);
		var weight10 = fractionX * (1 - fractionY);
		var weight01 = (1 - fractionX) * fractionY;
		var weight11 = fractionX * fractionY;
		for (var channel = 0; channel < 4; channel++)
		{
			var value = source[offset00 + channel] * weight00 +
				source[offset10 + channel] * weight10 +
				source[offset01 + channel] * weight01 +
				source[offset11 + channel] * weight11;
			destination[outputOffset + channel] = (byte)Math.Clamp((int)Math.Round(value), 0, 255);
		}
	}

	static Task<PhotoImageDamageTexture?> GetOldPhotoTextureAsync()
	{
		lock (OldPhotoTextureGate)
		{
			return _oldPhotoTextureTask ??= LoadOldPhotoTextureAsync();
		}
	}

	static async Task<PhotoImageDamageTexture?> LoadOldPhotoTextureAsync()
	{
		try
		{
			using var assetStream = await FileSystem.OpenAppPackageFileAsync(OldPhotoTextureAssetPath).ConfigureAwait(false);
			using var buffer = new MemoryStream();
			await assetStream.CopyToAsync(buffer).ConfigureAwait(false);
			var encoded = buffer.ToArray();
			using var textureStream = new InMemoryRandomAccessStream();
			using (var writer = new DataWriter(textureStream.GetOutputStreamAt(0)))
			{
				writer.WriteBytes(encoded);
				await writer.StoreAsync();
			}

			textureStream.Seek(0);
			var decoder = await BitmapDecoder.CreateAsync(textureStream);
			if (decoder.PixelWidth is 0 or > 4096 || decoder.PixelHeight is 0 or > 4096)
			{
				return null;
			}

			var pixelData = await decoder.GetPixelDataAsync(
				BitmapPixelFormat.Bgra8,
				BitmapAlphaMode.Straight,
				new BitmapTransform(),
				ExifOrientationMode.IgnoreExifOrientation,
				ColorManagementMode.DoNotColorManage);
			var bgra = pixelData.DetachPixelData();
			var width = checked((int)decoder.PixelWidth);
			var height = checked((int)decoder.PixelHeight);
			if (bgra.Length != checked(width * height * 4))
			{
				return null;
			}

			var luminance = new byte[checked(width * height)];
			for (var pixel = 0; pixel < luminance.Length; pixel++)
			{
				var index = pixel * 4;
				var blue = bgra[index];
				var green = bgra[index + 1];
				var red = bgra[index + 2];
				luminance[pixel] = (byte)Math.Clamp(
					Math.Round(red * 0.2126 + green * 0.7152 + blue * 0.0722),
					0,
					255);
			}

			return new PhotoImageDamageTexture(width, height, luminance);
		}
		catch
		{
			// The editor remains usable if an optional texture asset cannot be decoded.
			return null;
		}
	}
}

internal readonly record struct ImageResizeResult(byte[] Bytes, string Extension, bool WasResized, bool WasEdited);

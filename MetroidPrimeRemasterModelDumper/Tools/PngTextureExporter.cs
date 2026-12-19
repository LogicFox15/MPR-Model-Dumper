using ImageLibrary;
using ImageLibrary.PlatformSwizzle;
using SixLabors.ImageSharp;
using System;
using System.IO;

namespace DKCTF
{
    /// <summary>
    /// Exports PNG-based TXTR assets as individual 2D images.
    ///
    /// 3D textures are deswizzled one mip at a time and each Z slice is
    /// decoded independently. 2D/1D array textures are exported one layer
    /// per PNG. DDS-selected cubemaps and lightmaps are handled elsewhere.
    /// </summary>
    internal static class PngTextureExporter
    {
        /// <summary>
        /// True when this PNG texture produces multiple files and therefore
        /// needs a dedicated output folder.
        /// </summary>
        internal static bool RequiresLayerFolder(TXTR texture)
        {
            if (texture?.TextureHeader == null)
                return false;

            uint type = texture.TextureHeader.Type;

            // A volume is always exported as one folder of mip/slice images.
            if (type == 2)
                return true;

            // MPR types 4-7 use Depth as their physical array-layer count.
            return type >= 4 && type <= 7 && texture.TextureHeader.Depth > 1;
        }

        internal static void Export(TXTR texture, string outputPath)
        {
            if (texture == null)
                throw new ArgumentNullException(nameof(texture));

            if (texture.TextureHeader == null)
                throw new InvalidDataException("TXTR does not contain a HEAD chunk.");

            if (texture.BufferData == null || texture.BufferData.Length == 0)
                throw new InvalidDataException("TXTR does not contain decompressed GPU data.");

            if (texture.MipSizes == null || texture.MipSizes.Length == 0)
                throw new InvalidDataException("TXTR does not contain mip sizes.");

            if (!TXTR.FormatList.TryGetValue(texture.TextureHeader.Format, out TextureFormat format))
            {
                throw new NotSupportedException(
                    $"MPR texture format {texture.TextureHeader.Format} has no ImageLibrary mapping.");
            }

            var imageFormat = new ImageFormat(format);
            uint type = texture.TextureHeader.Type;

            if (type == 2)
            {
                ExportVolumeSlices(texture, outputPath, imageFormat);
                return;
            }

            if (type >= 4 && type <= 7 && texture.TextureHeader.Depth > 1)
            {
                ExportArrayLayers(texture, outputPath, imageFormat);
                return;
            }

            ExportSingleImage(texture, outputPath, imageFormat);
        }

        private static GenericTextureBase CreateTexture(
            TXTR texture,
            ImageFormat imageFormat,
            uint depth,
            uint arrayCount,
            TextureType textureType)
        {
            var swizzle = new PlatformSwizzleSwitch
            {
                // The TXTR header controls whether Tegra data is block-linear
                // or pitch-linear. Leaving this at its default misreads TileMode 1.
                TileMode = texture.TextureHeader.TileMode
            };

            return new GenericTextureBase
            {
                Width = texture.TextureHeader.Width,
                Height = texture.TextureHeader.Height,
                Depth = depth,
                ArrayCount = arrayCount,
                MipCount = checked((uint)texture.MipSizes.Length),
                Type = textureType,
                ImageFormat = imageFormat,
                // The pinned ImageLibrary's per-surface Switch deswizzler is
                // block-linear. Pitch-linear TXTR payloads are already linear,
                // so let the base platform expose the encoded surface bytes.
                PlatformSwizzle = texture.TextureHeader.TileMode == 1
                    ? new PlatformSwizzleBase()
                    : swizzle,
                Data = texture.BufferData
            };
        }

        private static void ExportSingleImage(
            TXTR texture,
            string outputPath,
            ImageFormat imageFormat)
        {
            var generic = CreateTexture(
                texture,
                imageFormat,
                depth: 1,
                arrayCount: 1,
                textureType: texture.TextureHeader.Type == 0
                    ? TextureType.Texture1D
                    : TextureType.Texture2D);

            SavePng(generic, outputPath, arrayLevel: 0, mipLevel: 0);
        }

        private static void ExportArrayLayers(
            TXTR texture,
            string outputPath,
            ImageFormat imageFormat)
        {
            uint layerCount = Math.Max(texture.TextureHeader.Depth, 1);
            if (layerCount > int.MaxValue)
                throw new InvalidDataException($"TXTR layer count {layerCount} is too large.");

            var textureType = texture.TextureHeader.Type == 4
                ? TextureType.Texture1D
                : TextureType.Texture2DArray;

            var generic = CreateTexture(
                texture,
                imageFormat,
                depth: 1,
                arrayCount: layerCount,
                textureType: textureType);

            string textureFolder = GetTextureFolder(outputPath);
            Directory.CreateDirectory(textureFolder);

            for (int layer = 0; layer < (int)layerCount; layer++)
            {
                string layerPath = Path.Combine(textureFolder, $"Layer_{layer:D3}.png");
                SavePng(generic, layerPath, arrayLevel: layer, mipLevel: 0);
            }
        }

        private static void ExportVolumeSlices(
            TXTR texture,
            string outputPath,
            ImageFormat imageFormat)
        {
            TXTR.STextureHeader header = texture.TextureHeader;

            if (ImageFormat.GetBlockDepth(imageFormat) != 1)
            {
                throw new NotSupportedException(
                    $"Cannot split 3D texture format {header.Format}: its image blocks have a depth greater than one.");
            }

            var volume = CreateTexture(
                texture,
                imageFormat,
                depth: Math.Max(header.Depth, 1),
                arrayCount: 1,
                textureType: TextureType.Texture3D);

            string textureFolder = GetTextureFolder(outputPath);
            Directory.CreateDirectory(textureFolder);

            for (int mip = 0; mip < texture.MipSizes.Length; mip++)
            {
                uint mipWidth = Math.Max(header.Width >> mip, 1);
                uint mipHeight = Math.Max(header.Height >> mip, 1);
                uint mipDepth = Math.Max(header.Depth >> mip, 1);

                byte[] mipData = header.TileMode == 1
                    ? GetPitchLinearMipData(texture, mip)
                    : ((PlatformSwizzleSwitch)volume.PlatformSwizzle).Deswizzle(volume, 0, mip);

                // HEAD.MipSizes stores the actual encoded payload size for this
                // complete mip level. Divide by its Z depth to get one slice.
                //
                // Do not use ImageFormat.GetSize() here: the pinned ImageLibrary
                // version calculates ASTC size using BitsPerPixel (128) as bytes
                // per block, overestimating ASTC payloads by 8x.
                uint mipPayloadSize = texture.MipSizes[mip];
                if (mipDepth == 0 || mipPayloadSize % mipDepth != 0)
                {
                    throw new InvalidDataException(
                        $"3D texture mip {mip} has an invalid payload size. " +
                        $"Mip payload is {mipPayloadSize} bytes for depth {mipDepth}.");
                }

                uint bytesPerSliceValue = mipPayloadSize / mipDepth;
                if (bytesPerSliceValue == 0 || bytesPerSliceValue > int.MaxValue ||
                    mipPayloadSize > int.MaxValue)
                {
                    throw new InvalidDataException(
                        $"3D texture mip {mip} has an unsupported slice/payload size: " +
                        $"{bytesPerSliceValue} bytes per slice, {mipPayloadSize} bytes total.");
                }

                int bytesPerSlice = (int)bytesPerSliceValue;
                int expectedMipSize = (int)mipPayloadSize;

                if (mipData.Length < expectedMipSize)
                {
                    throw new InvalidDataException(
                        $"3D texture mip {mip} is incomplete. TXTR HEAD specifies " +
                        $"{expectedMipSize} bytes ({bytesPerSlice} bytes per slice, " +
                        $"{mipDepth} slices), but deswizzling produced {mipData.Length} bytes.");
                }

                // Some deswizzle implementations return trailing alignment bytes.
                // HEAD.MipSizes is authoritative for the logical payload length.
                if (mipData.Length != expectedMipSize)
                    Array.Resize(ref mipData, expectedMipSize);

                string mipFolder = Path.Combine(textureFolder, $"Mip_{mip:D2}");
                Directory.CreateDirectory(mipFolder);

                for (int slice = 0; slice < (int)mipDepth; slice++)
                {
                    byte[] sliceData = new byte[bytesPerSlice];
                    Buffer.BlockCopy(
                        mipData,
                        checked(slice * bytesPerSlice),
                        sliceData,
                        0,
                        bytesPerSlice);

                    var imageTexture = new GenericTextureBase
                    {
                        Width = mipWidth,
                        Height = mipHeight,
                        Depth = 1,
                        ArrayCount = 1,
                        MipCount = 1,
                        Type = TextureType.Texture2D,
                        ImageFormat = imageFormat,
                        // The slice data is already linear; do not deswizzle it again.
                        PlatformSwizzle = new PlatformSwizzleBase(),
                        Data = sliceData
                    };

                    string slicePath = Path.Combine(mipFolder, $"Slice_{slice:D3}.png");
                    SavePng(imageTexture, slicePath, arrayLevel: 0, mipLevel: 0);
                }
            }
        }

        private static byte[] GetPitchLinearMipData(TXTR texture, int mipLevel)
        {
            long offset = 0;
            for (int mip = 0; mip < mipLevel; mip++)
                offset += texture.MipSizes[mip];

            uint mipSize = texture.MipSizes[mipLevel];
            long end = offset + mipSize;

            if (offset < 0 || end > texture.BufferData.Length || mipSize > int.MaxValue)
            {
                throw new InvalidDataException(
                    $"Pitch-linear mip {mipLevel} falls outside the decompressed TXTR payload.");
            }

            return texture.BufferData.AsSpan((int)offset, (int)mipSize).ToArray();
        }

        private static void SavePng(
            GenericTextureBase texture,
            string outputPath,
            int arrayLevel,
            int mipLevel)
        {
            string? outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(outputDirectory))
                Directory.CreateDirectory(outputDirectory);

            var settings = new ExportSettings
            {
                ArrayLevel = arrayLevel,
                MipLevel = mipLevel,
                CrossImageCubemap = false
            };

            using var image = texture.ToImage(settings);
            image.Save(outputPath);
        }

        private static string GetTextureFolder(string outputPath)
        {
            string fullPath = Path.GetFullPath(outputPath);
            string directory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
            string textureName = Path.GetFileNameWithoutExtension(fullPath);
            return Path.Combine(directory, textureName);
        }
    }
}

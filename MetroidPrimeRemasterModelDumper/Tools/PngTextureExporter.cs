using ImageLibrary;
using ImageLibrary.PlatformSwizzle;
using SixLabors.ImageSharp;
using System;
using System.IO;

namespace DKCTF
{
    /// <summary>
    /// Exports Prime 4 3D TXTR volumes as full-resolution Z-slice PNGs.
    /// Prime 4 uses its own TextureConverter deswizzle path because its TXTR
    /// header no longer contains the Switch tile-mode field.
    /// </summary>
    internal static class PngTextureExporter
    {
        internal static bool RequiresLayerFolder(TXTR texture)
        {
            return texture?.TextureHeader != null &&
                   texture.TextureHeader.Type == 2 &&
                   texture.TextureHeader.Depth > 1;
        }

        internal static void ExportVolumeSlices(TXTR texture, string outputPath)
        {
            if (texture == null)
                throw new ArgumentNullException(nameof(texture));
            if (texture.TextureHeader == null)
                throw new InvalidDataException("TXTR does not contain a HEAD chunk.");
            if (texture.TextureHeader.Type != 2)
                throw new InvalidDataException("TXTR is not a 3D volume texture.");
            if (texture.TextureHeader.Depth == 0)
                throw new InvalidDataException("3D TXTR reports zero depth.");
            if (texture.MipSizes == null || texture.MipSizes.Length == 0)
                throw new InvalidDataException("TXTR does not contain mip sizes.");
            if (!TXTR.FormatList.TryGetValue(texture.TextureHeader.Format, out TextureFormat format))
                throw new NotSupportedException(
                    $"Prime 4 texture format {texture.TextureHeader.Format} has no ImageLibrary mapping.");

            // The user-facing volume export only needs the full-resolution level.
            // Deswizzle the full chain because TextureConverter handles the TXTR
            // payload as one resource, then retain only the first mip's bytes.
            byte[] linearData = DdsTextureExporter.DeswizzleLinearData(texture);
            uint mipSize = texture.MipSizes[0];
            uint depth = texture.TextureHeader.Depth;

            if (mipSize == 0 || mipSize % depth != 0)
                throw new InvalidDataException(
                    $"3D TXTR mip 0 has invalid size {mipSize} for depth {depth}.");

            if (mipSize > int.MaxValue || linearData.Length < (int)mipSize)
                throw new InvalidDataException(
                    $"3D TXTR mip 0 is incomplete. HEAD specifies {mipSize} bytes, " +
                    $"but deswizzling produced {linearData.Length} bytes.");

            int bytesPerSlice = checked((int)(mipSize / depth));
            uint width = texture.TextureHeader.Width;
            uint height = texture.TextureHeader.Height;
            string fullPath = Path.GetFullPath(outputPath);
            string textureFolder = Path.Combine(
                Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory(),
                Path.GetFileNameWithoutExtension(fullPath));
            Directory.CreateDirectory(textureFolder);

            for (int slice = 0; slice < (int)depth; slice++)
            {
                byte[] sliceData = new byte[bytesPerSlice];
                Buffer.BlockCopy(
                    linearData,
                    checked(slice * bytesPerSlice),
                    sliceData,
                    0,
                    bytesPerSlice);

                var imageTexture = new GenericTextureBase
                {
                    Width = width,
                    Height = height,
                    Depth = 1,
                    ArrayCount = 1,
                    MipCount = 1,
                    Type = TextureType.Texture2D,
                    ImageFormat = new ImageFormat(format),
                    // TextureConverter has already returned linear surface bytes.
                    PlatformSwizzle = new PlatformSwizzleBase(),
                    Data = sliceData
                };

                string slicePath = Path.Combine(
                    textureFolder,
                    Path.GetFileNameWithoutExtension(outputPath) + $"_Slice_{slice:D3}.png");

                using var image = imageTexture.ToImage(new ExportSettings
                {
                    ArrayLevel = 0,
                    MipLevel = 0,
                    CrossImageCubemap = false
                });
                image.Save(slicePath);
            }
        }
    }
}

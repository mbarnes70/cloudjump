/// <summary>
/// Hash algorithm for frame change detection (average-hash / aHash).
/// </summary>
/// <remarks>
/// Uses standard aHash algorithm: downsample to 8x8 via area averaging, compute mean, build 64-bit hash.
/// Uses System.Numerics.BitOperations.PopCount for population count.
/// </summary>
public static class AverageHash
{
    /// <summary>Computes a 64-bit average-hash for the given BGRA pixel data.</summary>
    /// <param name="pixels">BGRA pixel data (width * height * 4 bytes).</param>
    /// <param name="width">Frame width in pixels.</param>
    /// <param name="height">Frame height in pixels.</param>
    /// <returns>64-long hash value as a ulong.</returns>
    public static ulong Compute(byte[] pixels, int width, int height)
    {
        if (pixels == null || pixels.Length == 0) return 0;

        const int smallWidth = 8;
        const int smallHeight = 8;
        double[] luminance = new double[smallWidth * smallHeight];

        // Downsample to 8x8 using area averaging
        double xStep = (double)width / smallWidth;
        double yStep = (double)height / smallHeight;

        for (int sy = 0; sy < smallHeight; sy++)
        {
            int yStart = (int)(sy * yStep);
            int yEnd = (int)Math.Min((sy + 1) * yStep, height);
            int yCount = yEnd - yStart;

            for (int sx = 0; sx < smallWidth; sx++)
            {
                int xStart = (int)(sx * xStep);
                int xEnd = (int)Math.Min((sx + 1) * xStep, width);
                int xCount = xEnd - xStart;

                double sum = 0;
                int count = 0;

                for (int y = yStart; y < yEnd; y++)
                {
                    for (int x = xStart; x < xEnd; x++)
                    {
                        int idx = (y * width + x) * 4;
                        byte b = pixels[idx];
                        byte g = pixels[idx + 1];
                        byte r = pixels[idx + 2];
                        // Luminance: 0.299R + 0.587G + 0.114B
                        sum += 0.299 * r + 0.587 * g + 0.114 * b;
                        count++;
                    }
                }

                luminance[sy * smallWidth + sx] = count > 0 ? sum / count : 0;
            }
        }

        // Compute average luminance
        double average = luminance.Average();

        // Build 64-bit hash: bit is 1 if pixel > average, 0 otherwise
        ulong hash = 0;
        for (int i = 0; i < smallWidth * smallHeight; i++)
        {
            if (luminance[i] > average)
            {
                // 1UL (not 1u): shifts >= 32 on a 32-bit int wrap, aliasing the
                // upper-half cells onto the lower 32 bits (P1-2 fix).
                hash |= 1UL << (63 - i);
            }
        }

        return hash;
    }

    /// <summary>Counts the number of differing bits between two hashes.</summary>
    public static int HammingDistance(ulong a, ulong b) => System.Numerics.BitOperations.PopCount(a ^ b);
}
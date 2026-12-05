using Licenta.Core.Dataset;
using Licenta.Core.Ml;
using Licenta.Tests.Dataset;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Inspection;

/// <summary>Pictures and answers of the ML server that the inspection tests share.</summary>
internal static class InspectionTestData
{
    public const int MapLength = 512 * 512;

    /// <summary>A defect map with <paramref name="count"/> pixels of <paramref name="value"/>, as PNG.</summary>
    public static byte[] MapPng(int count, byte value = 1, byte? otherValue = null, int otherCount = 0)
    {
        var pixels = new byte[MapLength];
        for (var i = 0; i < count; i++)
        {
            pixels[i] = value;
        }

        for (var i = 0; i < otherCount; i++)
        {
            pixels[count + i] = otherValue ?? value;
        }

        return MaskCodec.Encode(pixels);
    }

    /// <summary>A DEFECT answer that is consistent with itself: a type, pixels, and a map with exactly those pixels.</summary>
    public static MlPrediction Defect(int pixels = 120, int type = 1, double probability = 0.93, int inferenceMs = 41) =>
        FakeMlClient.Prediction(
            isDefect: true,
            probability: probability,
            defectType: type,
            defectPixels: pixels,
            maskPng: Convert.ToBase64String(MapPng(pixels, (byte)type)),
            inferenceMs: inferenceMs);

    /// <summary>A valid picture file of the given size; different seeds give different pictures.</summary>
    public static byte[] ImageFile(int seed = 1, int side = 64)
    {
        using var bitmap = TestImages.Pattern(side, side, seed);
        return TestImages.Png(bitmap);
    }

    public static CameraFrame Frame(int side = 64, byte shade = 90)
    {
        var bgra = new byte[side * side * 4];
        Array.Fill(bgra, shade);
        return new CameraFrame(side, side, bgra);
    }
}

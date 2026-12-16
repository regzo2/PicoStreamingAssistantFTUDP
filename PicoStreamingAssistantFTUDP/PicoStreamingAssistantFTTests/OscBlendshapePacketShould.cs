using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Pico4SAFTExtTrackingModule.PicoConnectors;

[TestClass]
public class OscBlendshapePacketShould
{
    [TestMethod]
    public void MapBusinessStreamingJawOpenMessage()
    {
        byte[] packet = BuildFloat("/avatar/parameters/JawOpen", 0.75f);
        float[] weights = new float[Pxr.BLEND_SHAPE_NUMS];

        Assert.IsTrue(OscBlendshapePacket.TryApply(packet, weights));
        Assert.AreEqual(0.75f, weights[(int)BlendShapeIndex.JawOpen], 0.0001f);
        Assert.AreEqual(0f, weights[(int)BlendShapeIndex.EyeLookDown_L], 0.0001f);
    }

    [TestMethod]
    public void IgnoreLegacyBinaryPackets()
    {
        byte[] packet = [0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00];
        float[] weights = new float[Pxr.BLEND_SHAPE_NUMS];

        Assert.IsFalse(OscBlendshapePacket.LooksLikeOsc(packet));
        Assert.IsFalse(OscBlendshapePacket.TryApply(packet, weights));
    }

    private static byte[] BuildFloat(string address, float value)
    {
        List<byte> bytes = [];
        AppendPadded(bytes, address);
        AppendPadded(bytes, ",f");
        Span<byte> raw = stackalloc byte[4];
        BinaryPrimitives.WriteSingleBigEndian(raw, value);
        bytes.AddRange(raw);
        return bytes.ToArray();
    }

    private static void AppendPadded(List<byte> bytes, string text)
    {
        bytes.AddRange(Encoding.ASCII.GetBytes(text));
        bytes.Add(0);
        while (bytes.Count % 4 != 0)
            bytes.Add(0);
    }
}

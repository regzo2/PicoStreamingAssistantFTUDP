using System.Buffers.Binary;
using System.Text;

namespace Pico4SAFTExtTrackingModule.PicoConnectors;

/// <summary>
/// Business Streaming 2.x with <c>faceTrackingTransferProtocol=2</c> does not send the legacy
/// <c>PxrFTInfo</c> datagram. It sends OSC to UDP 29765, one blendshape per message:
/// <c>/avatar/parameters/{BlendShapeIndex name}</c> with a big-endian float.
/// </summary>
public static class OscBlendshapePacket
{
    private static readonly Dictionary<string, int> s_nameToIndex = BuildNameMap();

    public static bool LooksLikeOsc(ReadOnlySpan<byte> packet)
        => packet.Length > 0 && (packet[0] == (byte)'/' || packet.StartsWith("#bundle"u8));

    public static bool TryApply(ReadOnlySpan<byte> packet, Span<float> weights)
    {
        if (weights.Length < Pxr.BLEND_SHAPE_NUMS || !LooksLikeOsc(packet))
            return false;

        return Apply(packet, weights, depth: 0);
    }

    private static bool Apply(ReadOnlySpan<byte> packet, Span<float> weights, int depth)
    {
        if (depth > 4)
            return false;

        if (packet.StartsWith("#bundle"u8))
        {
            // "#bundle\0" (8) + timetag (8)
            if (packet.Length < 16)
                return false;

            int offset = 16;
            bool any = false;
            while (offset + 4 <= packet.Length)
            {
                int size = BinaryPrimitives.ReadInt32BigEndian(packet[offset..]);
                offset += 4;
                if (size < 0 || offset + size > packet.Length)
                    return any;

                any |= Apply(packet.Slice(offset, size), weights, depth + 1);
                offset += size;
            }

            return any;
        }

        if (packet.Length < 4 || packet[0] != (byte)'/')
            return false;

        int addressEnd = packet.IndexOf((byte)0);
        if (addressEnd <= 1)
            return false;

        int tagStart = Align4(addressEnd + 1);
        if (tagStart >= packet.Length || packet[tagStart] != (byte)',')
            return false;

        int tagEndRelative = packet[tagStart..].IndexOf((byte)0);
        if (tagEndRelative <= 1)
            return false;

        ReadOnlySpan<byte> tags = packet.Slice(tagStart + 1, tagEndRelative - 1);
        int arg = Align4(tagStart + tagEndRelative + 1);
        string address = Encoding.ASCII.GetString(packet[..addressEnd]);
        int slash = address.LastIndexOf('/');
        string name = slash >= 0 ? address[(slash + 1)..] : address;
        bool matched = s_nameToIndex.TryGetValue(name, out int index);

        foreach (byte tag in tags)
        {
            switch (tag)
            {
                case (byte)'f':
                    if (arg + 4 > packet.Length)
                        return false;
                    if (matched)
                        weights[index] = BinaryPrimitives.ReadSingleBigEndian(packet[arg..]);
                    arg += 4;
                    // One blendshape message carries a single weight. Extra floats are ignored.
                    return matched;
                case (byte)'i':
                    if (arg + 4 > packet.Length)
                        return false;
                    if (matched)
                        weights[index] = BinaryPrimitives.ReadInt32BigEndian(packet[arg..]);
                    arg += 4;
                    return matched;
                case (byte)'T':
                    if (matched)
                        weights[index] = 1f;
                    return matched;
                case (byte)'F':
                    if (matched)
                        weights[index] = 0f;
                    return matched;
                default:
                    return false;
            }
        }

        return false;
    }

    private static int Align4(int index) => (index + 3) & ~3;

    private static Dictionary<string, int> BuildNameMap()
    {
        Dictionary<string, int> map = new(Pxr.BLEND_SHAPE_NUMS, StringComparer.Ordinal);
        foreach (BlendShapeIndex shape in Enum.GetValues<BlendShapeIndex>())
            map[shape.ToString()] = (int)shape;
        return map;
    }
}

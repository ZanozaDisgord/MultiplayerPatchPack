using System.Xml;
using System.Xml.Linq;

namespace MapSimLod;

// Shared with the offline save regression tests. Never accept a different map
// or a truncated list of individually serialized things.
internal sealed record SnapshotGuard(int Id, HashSet<string> Objects)
{
    internal static byte[] BindParent(byte[] xml,int parentId)
    {
        if(parentId<0) throw new InvalidDataException("Invalid parent ID");
        var data=xml.AsSpan();
        int start=data.IndexOf("<mapInfo>"u8);
        if(start<0) throw new InvalidDataException("No mapInfo");
        var section=data[start..];
        int end=section.IndexOf("</mapInfo>"u8);
        if(end<0) throw new InvalidDataException("Truncated mapInfo");
        var expected=System.Text.Encoding.UTF8.GetBytes($"<parent>WorldObject_{parentId}</parent>");
        section=section[..end];
        if(section.IndexOf(expected)>=0) return xml;
        var missing="<parent>null</parent>"u8;
        int offset=section.IndexOf(missing);
        if(offset<0) throw new InvalidDataException("Snapshot parent mismatch");
        using var buffer=new MemoryStream(xml.Length+expected.Length);
        buffer.Write(data[..(start+offset)]);
        buffer.Write(expected);
        buffer.Write(data[(start+offset+missing.Length)..]);
        return buffer.ToArray();
    }

    internal static SnapshotGuard Read(byte[] xml, int expected)
    {
        using var stream = new MemoryStream(xml, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 512L << 20 });
        if (!reader.ReadToFollowing("map")) throw new InvalidDataException("No map in snapshot");
        int depth = reader.Depth;
        int id = -1;
        bool list = false;
        var objects = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (reader.Depth == depth + 1 && reader.Name == "uniqueID")
            {
                if (id >= 0 || !int.TryParse(reader.ReadString(), out id) || id != expected)
                    throw new InvalidDataException("Map ID mismatch");
            }
            if (reader.Depth == depth + 1 && reader.Name == "things")
            {
                if (list) throw new InvalidDataException("Duplicate thing list");
                list = true;
                using var things = reader.ReadSubtree();
                while (things.Read())
                {
                    if (things.NodeType != XmlNodeType.Element || things.Depth != 1 || things.Name != "thing") continue;
                    using var item = things.ReadSubtree();
                    while (item.Read())
                    {
                        if (item.Depth != 1 || item.Name != "id" || item.NodeType != XmlNodeType.Element) continue;
                        string key = item.ReadString();
                        if (!string.IsNullOrEmpty(key) && !objects.Add(key))
                            throw new InvalidDataException("Duplicate thing ID " + key);
                        break;
                    }
                }
            }
        }
        if (id < 0 || !list || objects.Count == 0) throw new InvalidDataException("Missing map identity or empty snapshot");
        return new SnapshotGuard(id, objects);
    }

    internal void Verify(IEnumerable<string> live)
    {
        var missing = new HashSet<string>(Objects);
        missing.ExceptWith(live);
        if (missing.Count != 0)
            throw new InvalidDataException($"Map {Id}: {missing.Count}/{Objects.Count} objects missing, first {missing.First()}");
    }
}

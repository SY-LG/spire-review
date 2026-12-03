using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

// Build-only reference. Only the copy under obj is changed; the game provides the assembly at runtime.
byte[] image = File.ReadAllBytes(args[0]);
using var pe = new PEReader(new MemoryStream(image));
var reader = pe.GetMetadataReader();
var eventFields = reader.TypeDefinitions.SelectMany(handle =>
{
    var type = reader.GetTypeDefinition(handle);
    var eventNames = type.GetEvents().Select(e => reader.GetString(reader.GetEventDefinition(e).Name)).ToHashSet();
    return type.GetFields().Where(f => eventNames.Contains(reader.GetString(reader.GetFieldDefinition(f).Name)));
}).Select(f => MetadataTokens.GetRowNumber(f)).ToHashSet();
void Expose(TableIndex table, int flagsOffset)
{
    int start = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(table);
    int size = reader.GetTableRowSize(table);
    for (int i = 0; i < reader.GetTableRowCount(table); i++)
    {
        if (table == TableIndex.Field && eventFields.Contains(i + 1)) continue;
        var flags = image.AsSpan(start + i * size + flagsOffset, 2);
        int value = BinaryPrimitives.ReadUInt16LittleEndian(flags);
        int access = table == TableIndex.TypeDef ? ((value & 7) <= 1 ? 1 : 2) : 6;
        BinaryPrimitives.WriteUInt16LittleEndian(flags, (ushort)((value & ~7) | access));
    }
}
Expose(TableIndex.TypeDef, 0);
Expose(TableIndex.Field, 0);
Expose(TableIndex.MethodDef, 6);
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1]))!);
File.WriteAllBytes(args[1], image);

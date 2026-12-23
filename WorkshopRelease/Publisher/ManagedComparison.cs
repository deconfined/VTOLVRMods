using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace WorkshopPublisher;

internal sealed record ManagedComparison(bool? Equivalent, string Summary, string Details,
    string? InstalledCommit, string? StagedCommit, bool InstalledDirty)
{
    internal static ManagedComparison Compare(string installedPath, string stagedPath)
    {
        var installed = new Evidence();
        var staged = new Evidence();
        ManagedComparison Result(bool? equivalent, string summary, string explanation) => new(equivalent, summary,
            $"Installed: {installed}\nStaged: {staged}\nBuild stamps are informational, not proof of origin.\n{explanation}",
            installed.Commit, staged.Commit, installed.Dirty == "true");

        try
        {
            using var before = new PEReader(File.OpenRead(installedPath));
            var a = new Image(before, installed);
            using var after = new PEReader(File.OpenRead(stagedPath));
            var b = new Image(after, staged);
            var metadata = MetadataChanges(a, b);
            var details = new StringBuilder();
            int changes = 0;
            var remaining = b.Symbols().ToDictionary();
            foreach (var (key, handle) in a.Symbols())
            {
                if (!remaining.Remove(key, out var other)) Report("Removed", key);
                else if (!SameMember(a, handle, b, other)) Report("Changed", key);
            }
            foreach (var key in remaining.Keys) Report("Added", key);

            void Report(string action, Symbol key)
            {
                if (++changes > 60) return;
                string overload = key.Occurrence == 0 ? "" : $" (#{key.Occurrence + 1})";
                details.AppendLine($"{action} {key.Kind}: {Display(key.Name)}{overload}");
            }

            if (changes > 60) details.AppendLine($"… and {changes - 60} more symbol changes.");
            if (metadata.Count > 0) details.AppendLine("Changed metadata: " + string.Join(", ", metadata));
            string Counts(MetadataReader r) => $"{r.TypeDefinitions.Count} types, {r.MethodDefinitions.Count} methods, " +
                $"{r.FieldDefinitions.Count} fields, {r.ManifestResources.Count} resources";
            if (changes == 0 && metadata.Count == 0)
                return Result(true, "Managed match: " + Counts(a.Reader),
                    "IL, signatures, metadata, field data and embedded resources match. Build identifiers and debug paths are excluded.");
            details.Insert(0, $"Installed: {Counts(a.Reader)}\nStaged: {Counts(b.Reader)}\n");
            return Result(false, $"Managed differences · symbols: {changes} · metadata groups: {metadata.Count}", details.ToString().TrimEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or
            ArgumentException or InvalidOperationException or OverflowException or IndexOutOfRangeException or NotSupportedException)
        {
            return Result(null, "Managed comparison unavailable", ex is IOException or UnauthorizedAccessException
                ? "Could not read both DLLs. Review required."
                : "Invalid or unsupported .NET image, method, field data or resource. Review required.");
        }
    }

    private static string Display(string value) => string.Create(Math.Min(180, value.Length), value, (span, text) =>
    {
        for (int i = 0; i < span.Length; i++) span[i] = char.IsControl(text[i]) ? ' ' : text[i];
    });

    private sealed class Evidence
    {
        public string? Commit { get; private set; }
        public string? Dirty { get; private set; }
        public string? Version { get; private set; }
        private string? build;
        private bool legacy;
        public readonly HashSet<CustomAttributeHandle> Stamps = [];

        public override string ToString() => $"commit {Commit ?? "unknown"}{(legacy ? " (legacy informational version)" : "")}; " +
            $"dirty: {Dirty ?? "unknown"}; build: {Display(build ?? "unknown")}";

        public void Read(MetadataReader reader)
        {
            var values = new Dictionary<string, string>();
            string? suffix = null;
            foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = reader.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                var ctor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (ctor.Parent.Kind != HandleKind.TypeReference || !reader.StringComparer.Equals(ctor.Name, ".ctor")) continue;
                var type = reader.GetTypeReference((TypeReferenceHandle)ctor.Parent);
                if (type.ResolutionScope.Kind != HandleKind.AssemblyReference || !reader.StringComparer.Equals(type.Namespace, "System.Reflection")) continue;
                var scope = reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
                if (reader.GetString(scope.Name) is not ("mscorlib" or "System.Runtime" or "System.Private.CoreLib" or "netstandard")) continue;
                bool info = reader.StringComparer.Equals(type.Name, "AssemblyInformationalVersionAttribute");
                if (!info && !reader.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute")) continue;
                ReadOnlySpan<byte> signature = info ? [0x20, 1, 1, 0x0e] : [0x20, 2, 1, 0x0e, 0x0e];
                if (!reader.GetBlobContent(ctor.Signature).AsSpan().SequenceEqual(signature)) continue;
                var blob = reader.GetBlobReader(attribute.Value);
                if (blob.ReadUInt16() != 1) throw new BadImageFormatException();
                string? key = info ? null : blob.ReadSerializedString();
                string? value = blob.ReadSerializedString();
                if (value == null || blob.RemainingBytes != 2 || blob.ReadUInt16() != 0) continue;
                if (info)
                {
                    if (Version != null) throw new BadImageFormatException();
                    int plus = value.LastIndexOf('+');
                    if (plus > 0 && Hash(value[(plus + 1)..]) is { } hash)
                    {
                        suffix = hash;
                        value = value[..plus];
                    }
                    Version = value;
                }
                else if (key is "VTOLVRMods.Commit" or "VTOLVRMods.Build" or "VTOLVRMods.Dirty")
                {
                    if (key == "VTOLVRMods.Dirty" && value == "true") Dirty = value;
                    if (!values.TryAdd(key, value)) throw new BadImageFormatException();
                }
                else continue;
                Stamps.Add(handle);
            }
            legacy = !values.ContainsKey("VTOLVRMods.Commit") && suffix != null;
            Commit = legacy ? suffix : Hash(values.GetValueOrDefault("VTOLVRMods.Commit"));
            build = values.GetValueOrDefault("VTOLVRMods.Build");
            Dirty = values.GetValueOrDefault("VTOLVRMods.Dirty") switch { "true" => "true", "false" => "false", _ => null };
        }

        private static string? Hash(string? value) => value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit)
            ? value.ToLowerInvariant() : null;
    }

    private readonly record struct Symbol(string Kind, string Name, int Occurrence);

    // PEReader never loads the assembly or resolves dependencies. Compare the token space as well as
    // the method bodies: identical operand bytes can reference different code, constants or strings.
    private sealed class Image
    {
        public readonly PEReader Pe;
        public readonly MetadataReader Reader;
        public readonly Evidence Build;
        private readonly ImmutableArray<byte> metadata;
        public CorHeader Header => Pe.PEHeaders.CorHeader!;

        public Image(PEReader pe, Evidence build)
        {
            Pe = pe;
            Build = build;
            if (!pe.HasMetadata || pe.PEHeaders.CorHeader == null || (Header.Flags & (CorFlags.ILOnly | CorFlags.NativeEntryPoint)) != CorFlags.ILOnly ||
                Header.ManagedNativeHeaderDirectory.Size != 0 || Header.VtableFixupsDirectory.Size != 0 ||
                Header.CodeManagerTableDirectory.Size != 0 || Header.ExportAddressTableJumpsDirectory.Size != 0)
                throw new NotSupportedException();
            Reader = pe.GetMetadataReader(MetadataReaderOptions.None);
            if (!Reader.IsAssembly || Reader.MetadataKind != MetadataKind.Ecma335 || Reader.AssemblyFiles.Count != 0 ||
                Reader.GetTableRowCount(TableIndex.Module) != 1 || Reader.GetTableRowCount(TableIndex.EncMap) != 0 ||
                Reader.GetTableRowCount(TableIndex.EncLog) != 0) throw new NotSupportedException();
            build.Read(Reader);
            metadata = pe.GetMetadata().GetContent();
        }

        public ReadOnlySpan<byte> Heap(HeapIndex index) => metadata.AsSpan(Reader.GetHeapMetadataOffset(index), Reader.GetHeapSize(index));
        public ReadOnlySpan<byte> Table(TableIndex index) => metadata.AsSpan(Reader.GetTableMetadataOffset(index),
            checked(Reader.GetTableRowSize(index) * Reader.GetTableRowCount(index)));

        public IEnumerable<KeyValuePair<Symbol, EntityHandle>> Symbols()
        {
            var names = new Dictionary<(string, string), int>();
            KeyValuePair<Symbol, EntityHandle> Entry(string kind, string name, EntityHandle handle)
            {
                int occurrence = names.GetValueOrDefault((kind, name));
                names[(kind, name)] = occurrence + 1;
                return new(new(kind, name, occurrence), handle);
            }
            int fields = 0, methods = 0;
            foreach (var handle in Reader.TypeDefinitions)
            {
                var type = Reader.GetTypeDefinition(handle);
                string name = Reader.GetString(type.Name);
                var outer = type;
                for (int depth = 0; !outer.GetDeclaringType().IsNil; depth++)
                {
                    if (depth >= 64) throw new NotSupportedException();
                    outer = Reader.GetTypeDefinition(outer.GetDeclaringType());
                    name = Reader.GetString(outer.Name) + "+" + name;
                }
                if (!outer.Namespace.IsNil) name = Reader.GetString(outer.Namespace) + "." + name;
                yield return Entry("type", name, handle);
                foreach (var field in type.GetFields())
                {
                    fields++;
                    yield return Entry("field", name + "." + Reader.GetString(Reader.GetFieldDefinition(field).Name), field);
                }
                foreach (var method in type.GetMethods())
                {
                    methods++;
                    yield return Entry("method", name + "." + Reader.GetString(Reader.GetMethodDefinition(method).Name), method);
                }
            }
            if (fields != Reader.FieldDefinitions.Count || methods != Reader.MethodDefinitions.Count)
                throw new BadImageFormatException();
            foreach (var resource in Reader.ManifestResources)
                yield return Entry("resource", Reader.GetString(Reader.GetManifestResource(resource).Name), resource);
        }

        public BlobReader Body(MethodDefinition method)
        {
            int rva = method.RelativeVirtualAddress;
            if (rva == 0) return default;
            if ((method.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL) throw new NotSupportedException();
            // Includes method header, locals token, IL and exception sections, not just the instruction stream.
            return Pe.GetSectionData(rva).GetReader(0, Pe.GetMethodBody(rva).Size);
        }

        public BlobReader InitialValue(FieldDefinition field)
        {
            int rva = field.GetRelativeVirtualAddress();
            if (rva == 0 && (field.Attributes & FieldAttributes.HasFieldRVA) == 0) return default;
            var signature = Reader.GetBlobReader(field.Signature);
            if (rva == 0 || signature.ReadSignatureHeader().Kind != SignatureKind.Field) throw new BadImageFormatException();
            int size = (SignatureTypeCode)signature.ReadByte() switch
            {
                SignatureTypeCode.Boolean or SignatureTypeCode.SByte or SignatureTypeCode.Byte => 1,
                SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 or SignatureTypeCode.Char => 2,
                SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 or SignatureTypeCode.Single => 4,
                SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 or SignatureTypeCode.Double => 8,
                (SignatureTypeCode)SignatureTypeKind.ValueType => StaticDataSize(signature.ReadTypeHandle()),
                _ => throw new NotSupportedException()
            };
            if (size <= 0 || signature.RemainingBytes != 0) throw new NotSupportedException();
            return Pe.GetSectionData(rva).GetReader(0, size);
        }

        // Compiler array initializers use an empty explicit-layout value type whose declared size
        // is the data length. Don't infer sizes for arbitrary structures from the next RVA or padding.
        private int StaticDataSize(EntityHandle handle)
        {
            if (handle.Kind != HandleKind.TypeDefinition) throw new NotSupportedException();
            var type = Reader.GetTypeDefinition((TypeDefinitionHandle)handle);
            if ((type.Attributes & TypeAttributes.LayoutMask) != TypeAttributes.ExplicitLayout || type.GetFields().Count != 0)
                throw new NotSupportedException();
            return type.GetLayout().Size;
        }

        public BlobReader Resource(ManifestResource resource)
        {
            if (!resource.Implementation.IsNil) throw new NotSupportedException();
            var directory = Header.ResourcesDirectory;
            int offset = checked((int)resource.Offset);
            var section = Pe.GetSectionData(checked(directory.RelativeVirtualAddress + offset));
            int length = section.GetReader().ReadInt32();
            if (length < 0 || (long)offset + 4 + length > directory.Size) throw new BadImageFormatException();
            return section.GetReader(4, length);
        }
    }

    private static bool SameBytes(BlobReader a, BlobReader b)
    {
        if (a.Length != b.Length) return false;
        while (a.RemainingBytes >= sizeof(long)) if (a.ReadInt64() != b.ReadInt64()) return false;
        while (a.RemainingBytes > 0) if (a.ReadByte() != b.ReadByte()) return false;
        return true;
    }

    private static bool SameMember(Image a, EntityHandle x, Image b, EntityHandle y)
    {
        var left = a.Reader;
        var right = b.Reader;
        bool Blob(BlobHandle l, BlobHandle r) => SameBytes(left.GetBlobReader(l), right.GetBlobReader(r));
        if (!SameAttributes(a, left.GetCustomAttributes(x), b, right.GetCustomAttributes(y))) return false;
        switch (x.Kind)
        {
            case HandleKind.TypeDefinition:
                var t = left.GetTypeDefinition((TypeDefinitionHandle)x);
                var u = right.GetTypeDefinition((TypeDefinitionHandle)y);
                return t.Attributes == u.Attributes && t.BaseType == u.BaseType && t.GetLayout().Equals(u.GetLayout());
            case HandleKind.MethodDefinition:
                var m = left.GetMethodDefinition((MethodDefinitionHandle)x);
                var n = right.GetMethodDefinition((MethodDefinitionHandle)y);
                return m.Attributes == n.Attributes && m.ImplAttributes == n.ImplAttributes && Blob(m.Signature, n.Signature) &&
                    SameBytes(a.Body(m), b.Body(n));
            case HandleKind.FieldDefinition:
                var f = left.GetFieldDefinition((FieldDefinitionHandle)x);
                var g = right.GetFieldDefinition((FieldDefinitionHandle)y);
                if (f.Attributes != g.Attributes || f.GetOffset() != g.GetOffset() || !Blob(f.Signature, g.Signature) ||
                    !SameBytes(a.InitialValue(f), b.InitialValue(g))) return false;
                var l = f.GetDefaultValue();
                var r = g.GetDefaultValue();
                if (l.IsNil || r.IsNil) return l.IsNil == r.IsNil;
                var lc = left.GetConstant(l);
                var rc = right.GetConstant(r);
                return lc.TypeCode == rc.TypeCode && Blob(lc.Value, rc.Value);
            case HandleKind.ManifestResource:
                var p = left.GetManifestResource((ManifestResourceHandle)x);
                var q = right.GetManifestResource((ManifestResourceHandle)y);
                return p.Attributes == q.Attributes && SameBytes(a.Resource(p), b.Resource(q));
            default: throw new NotSupportedException();
        }
    }

    private static bool SameAttributes(Image a, CustomAttributeHandleCollection left, Image b, CustomAttributeHandleCollection right)
    {
        var l = left.GetEnumerator();
        var r = right.GetEnumerator();
        while (true)
        {
            bool moreLeft, moreRight;
            do { moreLeft = l.MoveNext(); } while (moreLeft && a.Build.Stamps.Contains(l.Current));
            do { moreRight = r.MoveNext(); } while (moreRight && b.Build.Stamps.Contains(r.Current));
            if (!moreLeft || !moreRight) return moreLeft == moreRight;
            var x = a.Reader.GetCustomAttribute(l.Current);
            var y = b.Reader.GetCustomAttribute(r.Current);
            if (x.Parent != y.Parent || x.Constructor != y.Constructor ||
                !SameBytes(a.Reader.GetBlobReader(x.Value), b.Reader.GetBlobReader(y.Value))) return false;
        }
    }

    private static List<string> MetadataChanges(Image a, Image b)
    {
        var changes = new List<string>();
        var x = a.Reader;
        var y = b.Reader;
        var left = x.GetModuleDefinition();
        var right = y.GetModuleDefinition();
        if (a.Pe.PEHeaders.CoffHeader.Machine != b.Pe.PEHeaders.CoffHeader.Machine ||
            a.Pe.PEHeaders.CoffHeader.Characteristics != b.Pe.PEHeaders.CoffHeader.Characteristics ||
            a.Header.MajorRuntimeVersion != b.Header.MajorRuntimeVersion || a.Header.MinorRuntimeVersion != b.Header.MinorRuntimeVersion ||
            a.Header.Flags != b.Header.Flags || a.Header.EntryPointTokenOrRelativeVirtualAddress != b.Header.EntryPointTokenOrRelativeVirtualAddress ||
            x.MetadataVersion != y.MetadataVersion || left.Generation != right.Generation || x.GetString(left.Name) != y.GetString(right.Name) ||
            x.GetGuid(left.GenerationId) != y.GetGuid(right.GenerationId) || x.GetGuid(left.BaseGenerationId) != y.GetGuid(right.BaseGenerationId))
            changes.Add("module/platform");
        if (!a.Heap(HeapIndex.String).SequenceEqual(b.Heap(HeapIndex.String))) changes.Add("names");
        if (!a.Heap(HeapIndex.UserString).SequenceEqual(b.Heap(HeapIndex.UserString))) changes.Add("IL string literals");
        if (a.Build.Version != b.Build.Version || !SameAttributes(a, x.CustomAttributes, b, y.CustomAttributes)) changes.Add("attributes");
        for (var table = TableIndex.TypeRef; table <= TableIndex.GenericParamConstraint; table++)
            if (table != TableIndex.CustomAttribute && !SameTable(a, b, table)) changes.Add(table.ToString());
        return changes;
    }

    // ECMA-335 II.22: preserve every row and token in order. Blob offsets move when a build
    // stamp changes length, so compare the referenced bytes instead. All other indices are
    // compared verbatim. Method and FieldRVA locations are compared by content above.
    private static bool SameTable(Image a, Image b, TableIndex table)
    {
        int count = a.Reader.GetTableRowCount(table);
        if (count != b.Reader.GetTableRowCount(table)) return false;
        if (count == 0) return true;
        int width = a.Reader.GetTableRowSize(table);
        int blob = a.Reader.GetTableRowSize(TableIndex.StandAloneSig);
        if (width != b.Reader.GetTableRowSize(table) || blob != b.Reader.GetTableRowSize(TableIndex.StandAloneSig)) return false;
        var left = a.Table(table);
        var right = b.Table(table);
        int start = table is TableIndex.MethodDef or TableIndex.FieldRva ? 4 : 0;
        int index = table switch
        {
            TableIndex.Assembly => 16, // public key
            TableIndex.AssemblyRef => 12, // public key/token; hash is also a blob
            TableIndex.MethodDef => 8 + a.Reader.GetTableRowSize(TableIndex.ModuleRef), // RVA, flags, name
            TableIndex.Field or TableIndex.MemberRef or TableIndex.Constant or TableIndex.FieldMarshal or
            TableIndex.DeclSecurity or TableIndex.StandAloneSig or TableIndex.Property or TableIndex.TypeSpec or
            TableIndex.File or TableIndex.MethodSpec => width - blob,
            _ => width
        };
        if (start == 0 && index == width) return left.SequenceEqual(right);
        for (int i = 0; i < left.Length; i += width)
        {
            var l = left.Slice(i, width);
            var r = right.Slice(i, width);
            if (!l[start..index].SequenceEqual(r[start..index])) return false;
            if (index == width) continue;
            if (!SameBytes(Value(a, l[index..]), Value(b, r[index..]))) return false;
            int end = table == TableIndex.AssemblyRef ? width - blob : width;
            if (!l[(index + blob)..end].SequenceEqual(r[(index + blob)..end])) return false;
            if (end != width && !SameBytes(Value(a, l[end..]), Value(b, r[end..]))) return false;
        }
        return true;

        BlobReader Value(Image image, ReadOnlySpan<byte> row) => image.Reader.GetBlobReader(MetadataTokens.BlobHandle(
            blob == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(row) : BinaryPrimitives.ReadInt32LittleEndian(row)));
    }
}

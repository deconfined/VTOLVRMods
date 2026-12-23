using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace WorkshopPublisher;

internal static class ManagedComparisonChecks
{
    private const string Old = "1234567890123456789012345678901234567890";
    private const string New = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";

    internal static void Run(string sandbox)
    {
        var dir = Directory.CreateDirectory(Path.Combine(sandbox, "managed-comparison")).FullName;
        string original = Path.Combine(dir, "original.dll");
        string other = Path.Combine(dir, "other.dll");
        ManagedComparison Expect(bool? equivalent, params string[] details)
        {
            var result = ManagedComparison.Compare(original, other);
            if (result.Equivalent != equivalent || !details.All(s => result.Details.Contains(s, StringComparison.Ordinal)))
                throw new Exception($"Expected managed comparison {equivalent} with {string.Join(", ", details)}: {result.Summary}\n{result.Details}");
            return result;
        }

        Write(original, commit: Old, dirty: "true", build: "Release SDK 10 local");
        Write(other, commit: New, build: "Release SDK 10 CI 1234");
        var rebuild = Expect(true, "Release SDK 10 local", "Release SDK 10 CI 1234");
        if (!rebuild.InstalledDirty || rebuild.InstalledCommit != Old || rebuild.StagedCommit != New)
            throw new Exception("An equivalent rebuild hid its dirty origin or full commit IDs");
        Write(original, version: "1.2.3+" + Old);
        Write(other);
        var legacy = Expect(true, "legacy");
        if (legacy.InstalledCommit != Old || legacy.StagedCommit != null) throw new Exception("Incorrect legacy commit evidence");
        Write(original, commit: "bad", version: "1.2.3+" + Old);
        if (ManagedComparison.Compare(original, other).InstalledCommit != null) throw new Exception("Invalid stamp accepted as a commit");

        Write(original);
        Write(other, value: 22);
        Expect(false, "Changed method: Flight.Thrust");
        Write(other, target: nameof(Math.Sign)); // Same operand token, different MemberRef.
        Expect(false);
        Write(other, literal: "yaw");
        Expect(false, "IL string literals");
        Write(other, constant: 18);
        Expect(false, "Changed field: Flight.Range");
        Write(other, data: 88);
        Expect(false, "Changed field: Flight.Table");
        Write(other, resource: 42);
        Expect(false, "Changed resource: model");
        Write(other, mode: "alternate");
        Expect(false, "attributes");
        Write(other, version: "1.2.3+non-git");
        Expect(false, "attributes");
        Write(other, extra: true);
        Expect(false, "Added type: Control", "Added method: Control.Roll", "Added field: Control.Trim");
        (original, other) = (other, original);
        Expect(false, "Removed type: Control", "Removed method: Control.Roll", "Removed field: Control.Trim");
        Write(other, flags: (CorFlags)0);
        Expect(null);
        File.WriteAllBytes(other, [0x4d, 0x5a]);
        Expect(null);
        File.Delete(other);
        Expect(null);
    }

    // Persist metadata and IL directly; no SDK process, game dependencies or loading the generated files.
    private static void Write(string path, string? commit = null, string dirty = "false", string build = "Release SDK 10 CI",
        string version = "1.2.3", int value = 21, string target = nameof(Math.Abs), string literal = "rpm", int constant = 17,
        byte data = 7, byte resource = 41, string mode = "default", bool extra = false, CorFlags flags = CorFlags.ILOnly)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("Pilot") { Version = new Version(1, 2, 3, 0) }, typeof(object).Assembly);
        var module = assembly.DefineDynamicModule("Pilot.dll");
        void Stamp(string key, string text) => assembly.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!, [key, text]));
        assembly.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!, [version]));
        Stamp("FlightMode", mode);
        if (commit != null)
        {
            Stamp("VTOLVRMods.Commit", commit);
            Stamp("VTOLVRMods.Dirty", dirty);
            Stamp("VTOLVRMods.Build", build);
        }
        const TypeAttributes typeFlags = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed;
        const MethodAttributes methodFlags = MethodAttributes.Public | MethodAttributes.Static;
        const FieldAttributes fieldFlags = FieldAttributes.Public | FieldAttributes.Static;
        var type = module.DefineType("Flight", typeFlags);
        type.DefineField("Range", typeof(int), fieldFlags | FieldAttributes.Literal).SetConstant(constant);
        type.DefineInitializedData("Table", [1, 2, 3, data], fieldFlags);
        var il = type.DefineMethod("Thrust", methodFlags, typeof(int), Type.EmptyTypes).GetILGenerator();
        il.Emit(OpCodes.Ldstr, literal);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_I4, value);
        il.Emit(OpCodes.Call, typeof(Math).GetMethod(target, [typeof(int)])!);
        il.Emit(OpCodes.Ret);
        type.CreateType();
        if (extra)
        {
            var control = module.DefineType("Control", typeFlags);
            control.DefineField("Trim", typeof(int), fieldFlags);
            control.DefineMethod("Roll", methodFlags, typeof(void), Type.EmptyTypes).GetILGenerator().Emit(OpCodes.Ret);
            control.CreateType();
        }

        var metadata = assembly.GenerateMetadata(out var methods, out var fields);
        var resources = new BlobBuilder();
        resources.WriteInt32(1);
        resources.WriteByte(resource);
        metadata.AddManifestResource(ManifestResourceAttributes.Public, metadata.GetOrAddString("model"), default, 0);
        var builder = new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata),
            methods, fields, resources, flags: flags);
        var image = new BlobBuilder();
        builder.Serialize(image);
        using var stream = File.Create(path);
        image.WriteContentTo(stream);
    }
}

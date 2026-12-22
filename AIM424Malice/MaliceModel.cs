using System.IO;
using UnityEngine;

namespace AIM424Malice
{
    internal static class MaliceModel
    {
        private const string ModelName = "AIM424_Malice";
        private const string ResourceName = "AIM424Malice.Assets.Malice.bin";
        private static Mesh mesh;
        private static Material material;
        private static Texture2D albedo;
        private static Texture2D metallicSmoothness;

        internal static Transform Attach(GameObject missilePrefab)
        {
            if (!material) LoadAssets();

            var model = new GameObject(ModelName) { layer = missilePrefab.layer };
            model.transform.SetParent(missilePrefab.transform, false);
            model.AddComponent<MeshFilter>().sharedMesh = mesh;
            model.AddComponent<MeshRenderer>().sharedMaterial = material;
            return model.transform;
        }

        private static void LoadAssets()
        {
            var shader = Shader.Find("Standard");
            if (!shader) throw new System.InvalidOperationException("Unity Standard shader is unavailable");

            var stream = typeof(MaliceModel).Assembly.GetManifestResourceStream(ResourceName);
            if (stream == null) throw new FileNotFoundException("Missing embedded fleet model", ResourceName);
            using (var reader = new BinaryReader(stream))
            {
                // Convert-Malice.ps1 writes Unity-space position, normal and UV per vertex.
                int vertexCount = reader.ReadInt32();
                int indexCount = reader.ReadInt32();
                var vertices = new Vector3[vertexCount];
                var normals = new Vector3[vertexCount];
                var uv = new Vector2[vertexCount];
                for (int i = 0; i < vertexCount; i++)
                {
                    vertices[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    normals[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    uv[i] = new Vector2(reader.ReadSingle(), reader.ReadSingle());
                }
                var indices = new ushort[indexCount];
                for (int i = 0; i < indexCount; i++) indices[i] = reader.ReadUInt16();

                mesh = new Mesh { name = ModelName, vertices = vertices, normals = normals, uv = uv };
                mesh.SetTriangles(indices, 0);
                mesh.UploadMeshData(true);
                albedo = ReadTexture(reader, "Malice_BaseColor", false);
                metallicSmoothness = ReadTexture(reader, "Malice_MetallicSmoothness", true);
            }

            material = new Material(shader) { name = ModelName, mainTexture = albedo };
            material.SetTexture("_MetallicGlossMap", metallicSmoothness);
            material.EnableKeyword("_METALLICGLOSSMAP");
        }

        private static Texture2D ReadTexture(BinaryReader reader, string name, bool linear)
        {
            byte[] image = reader.ReadBytes(reader.ReadInt32());
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear) { name = name };
            if (!ImageConversion.LoadImage(texture, image, true))
            {
                Object.Destroy(texture);
                throw new InvalidDataException("Could not decode " + name);
            }
            texture.filterMode = FilterMode.Trilinear;
            texture.anisoLevel = 4;
            return texture;
        }

        internal static void Cleanup()
        {
            Object.Destroy(material);
            Object.Destroy(albedo);
            Object.Destroy(metallicSmoothness);
            Object.Destroy(mesh);
            material = null;
            albedo = null;
            metallicSmoothness = null;
            mesh = null;
        }
    }
}

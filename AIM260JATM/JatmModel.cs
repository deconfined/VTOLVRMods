using System;
using System.IO;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AIM260JATM
{
    internal static class JatmModel
    {
        private const string Resource = "AIM260JATM.Assets.JATM.bin";

        private static Mesh mesh;
        private static Material material;
        private static Texture2D albedo;
        private static Texture2D metallic;

        internal static Transform Attach(GameObject missilePrefab)
        {
            if (missilePrefab == null) throw new ArgumentNullException(nameof(missilePrefab));

            EnsureLoaded();
            GameObject model = new GameObject("AIM260_JATM");
            model.layer = missilePrefab.layer;
            model.transform.SetParent(missilePrefab.transform, false);
            model.transform.localPosition = Vector3.zero;
            model.transform.localRotation = Quaternion.identity;
            model.transform.localScale = Vector3.one;
            model.AddComponent<MeshFilter>().sharedMesh = mesh;
            model.AddComponent<MeshRenderer>().sharedMaterial = material;
            return model.transform;
        }

        internal static void Cleanup()
        {
            Destroy(ref material);
            Destroy(ref metallic);
            Destroy(ref albedo);
            Destroy(ref mesh);
        }

        private static void EnsureLoaded()
        {
            if (mesh != null && material != null) return;

            Cleanup();
            try
            {
                using (Stream stream = typeof(JatmModel).Assembly.GetManifestResourceStream(Resource))
                {
                    if (stream == null) throw new InvalidOperationException("Missing embedded resource " + Resource);
                    using (BinaryReader reader = new BinaryReader(stream))
                    {
                        mesh = ReadMesh(reader);
                        albedo = ReadTexture(reader, "JATM_Albedo", false);
                        metallic = ReadTexture(reader, "JATM_MetallicSmoothness", true);
                    }
                }

                Shader shader = Shader.Find("Standard");
                if (shader == null) throw new InvalidOperationException("Unity Standard shader was not found");

                material = new Material(shader) { name = "AIM260_JATM" };
                material.SetTexture("_MainTex", albedo);
                material.SetTexture("_MetallicGlossMap", metallic);
                material.SetFloat("_Metallic", 1f);
                material.SetFloat("_GlossMapScale", 1f);
                material.EnableKeyword("_METALLICGLOSSMAP");
            }
            catch
            {
                Cleanup();
                throw;
            }
        }

        private static Mesh ReadMesh(BinaryReader reader)
        {
            int vertexCount = reader.ReadInt32();
            int indexCount = reader.ReadInt32();
            Vector3[] vertices = new Vector3[vertexCount];
            Vector3[] normals = new Vector3[vertexCount];
            Vector2[] uvs = new Vector2[vertexCount];
            for (int i = 0; i < vertexCount; i++)
            {
                vertices[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                normals[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                uvs[i] = new Vector2(reader.ReadSingle(), reader.ReadSingle());
            }

            int[] triangles = new int[indexCount];
            for (int i = 0; i < indexCount; i++)
                triangles[i] = reader.ReadUInt16();

            Mesh loaded = new Mesh { name = "AIM260_JATM" };
            loaded.vertices = vertices;
            loaded.normals = normals;
            loaded.uv = uvs;
            loaded.triangles = triangles;
            loaded.RecalculateBounds();
            loaded.UploadMeshData(true);
            return loaded;
        }

        private static Texture2D ReadTexture(BinaryReader reader, string name, bool linear)
        {
            int length = reader.ReadInt32();
            byte[] encoded = reader.ReadBytes(length);
            Texture2D texture = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear)
            {
                name = name,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 4
            };
            if (!texture.LoadImage(encoded, true))
            {
                Object.Destroy(texture);
                throw new InvalidOperationException("Failed to decode " + name);
            }
            return texture;
        }

        private static void Destroy<T>(ref T asset) where T : Object
        {
            if (asset == null) return;
            Object.Destroy(asset);
            asset = null;
        }
    }
}

using System;
using System.Collections.Generic;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        // The authoring outline remains in an XZ plane. Sample after applying
        // the panel's yaw and scale, then convert the vertical displacement back
        // to normalized mesh space. Adjacent pieces meet at the same altitude.
        private void GradePrimitive(GameObject obj, PrimitivePlacement item, Vector3[] vertices)
        {
            var transform = obj.transform;
            var origin = transform.localPosition;
            var axis = transform.localRotation;
            var scale = transform.localScale;
            float shift = origin.y - item.position.y;
            for (int i = 0; i < vertices.Length; ++i)
            {
                var q = origin + axis * Vector3.Scale(vertices[i], scale);
                vertices[i].y += (elevation.Height(q.x, q.z) - shift) / scale.y;
            }
        }

        private GradedApron pavingSource;

        private void RaiseApron(Mesh mesh)
        {
            if (elevation == null) return;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            mesh.RecalculateBounds();
            var grid = new GradedApron(this, mesh.bounds);
            grid.Protect(RoadMesh.vertices, RoadMesh.triangles);
            if (pitSurface != null)
                grid.Protect(Array.ConvertAll<Point3,Vector3>(pitSurface.Vertices, V), pitSurface.Triangles);
            grid.Write(mesh);
            if (waterfront && !physicsOnly) pavingSource = grid;
            FeatureLog.Source.LogInfo("Graded apron built with " + mesh.vertexCount +
                " vertices in " + timer.ElapsedMilliseconds + " ms");
        }

        // Separate from the colliding grass. Use its exact tessellation so
        // concrete cannot cut through a crest, expose grass, or cover asphalt.
        // This mesh's first face is the wide horizontal paving under the city.
        private void RaisePaving(Mesh mesh, Vector3 origin)
        {
            if (elevation == null) return;
            var ground = ApronCollider.sharedMesh;
            var surfaces = new int[mesh.subMeshCount][];
            for (int i = 0; i < surfaces.Length; ++i) surfaces[i] = mesh.GetTriangles(i);
            int[] first = surfaces[0];
            if (first.Length < 6 || first[0]!=0 || first[1]!=1 || first[2]!=2 ||
                first[3]!=0 || first[4]!=2 || first[5]!=3) return;
            var points = mesh.vertices;
            if (pavingSource != null)
            {
                pavingSource.Drape(ref points, surfaces, origin);
                pavingSource = null;
            }
            var apron = ground.vertices;
            var indices = ground.triangles;
            int start = points.Length;
            Array.Resize(ref points, start + apron.Length);
            // The authored 7 mm recess keeps paving underneath the road and
            // above the 12 mm recessed dirt. Preserve the original height.
            var lift = new Vector3(-origin.x,-KerbRampBuilder.RunoffHeight,-origin.z);
            for (int i = 0; i < apron.Length; ++i) points[start + i] = apron[i] + lift;
            for (int i = 0; i < indices.Length; ++i) indices[i] += start;
            int offset = indices.Length;
            Array.Resize(ref indices, offset + first.Length - 6);
            Array.Copy(first, 6, indices, offset, first.Length - 6);
            surfaces[0] = indices;
            mesh.Clear();
            if (points.Length > 65535) mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = points;
            mesh.subMeshCount = surfaces.Length;
            for (int i = 0; i < surfaces.Length; ++i) mesh.SetTriangles(surfaces[i], i, false);
            pavedApron = true;
            // AdaptWaterfront rebuilds normals and bounds after all deformations.
        }

        // The visual and dedicated-server builds use exactly the same apron.
        // Only tiles close to driving surfaces and shorelines need a fine grid.
        // The fan on a coarse neighbour consumes every fine boundary vertex,
        // avoiding T-junctions in the wheel-ray mesh.
        private sealed class GradedApron
        {
            private const int Divisions = 8;
            private readonly ProofSceneGeometry owner;
            private readonly float left, bottom, dx, dz;
            private readonly int nx, nz, stride;
            private readonly bool[,] dense;
            private readonly int[] starts;
            private readonly Dictionary<int,float> ceiling = new Dictionary<int,float>();
            private readonly Dictionary<int,int> lattice = new Dictionary<int,int>();
            private readonly List<Vector3> vertices = new List<Vector3>();
            private readonly List<int> indices = new List<int>();

            internal GradedApron(ProofSceneGeometry owner, Bounds bounds)
            {
                this.owner = owner;
                left = bounds.min.x;
                bottom = bounds.min.z;
                float tile = Mathf.Max(8, Mathf.Max(bounds.size.x, bounds.size.z) / 180f);
                nx = Math.Max(1, Mathf.CeilToInt(bounds.size.x / tile));
                nz = Math.Max(1, Mathf.CeilToInt(bounds.size.z / tile));
                dx = bounds.size.x / (nx * Divisions);
                dz = bounds.size.z / (nz * Divisions);
                stride = nx * Divisions + 1;
                dense = new bool[nx,nz];
                starts = new int[nx*nz+1];
                float radius = Divisions * .5f * Mathf.Sqrt(dx*dx+dz*dz);
                for (int z = 0; z < nz; ++z)
                    for (int x = 0; x < nx; ++x)
                    {
                        float cx = left + (x + .5f) * Divisions * dx;
                        float cz = bottom + (z + .5f) * Divisions * dz;
                        float distance = owner.elevation.Distance(cx,cz);
                        // The open sea closes far outside the active circuit.
                        // Beyond the profile's 110 m blend there is no relief
                        // to refine. Allow the maximum double-width miter.
                        dense[x,z] = distance <= radius + owner.elevation.HalfWidth + 3 ||
                                     (distance <= radius + 2*owner.elevation.HalfWidth + 110 &&
                                      owner.NearShore(cx,cz,radius + 2));
                    }
            }

            // A grid crossing a change of grade can otherwise poke up through
            // the road between samples. For every cell touched by a ribbon
            // triangle, cap all four corners by its plane. Linear interpolation
            // then preserves the full 100 mm separation over the whole overlap.
            internal void Protect(Vector3[] points, int[] triangles)
            {
                for (int t=0; t<triangles.Length; t+=3)
                {
                    var a = points[triangles[t]];
                    var b = points[triangles[t+1]];
                    var c = points[triangles[t+2]];
                    var n = Vector3.Cross(b-a,c-a);
                    if (Mathf.Abs(n.y) < 1e-8f) continue;
                    if (n.y < 0) {var swap = c; c = b; b = swap;}
                    float sx = -n.x/n.y, sz = -n.z/n.y;
                    int x0 = Mathf.Max(0, Mathf.FloorToInt((Mathf.Min(a.x,b.x,c.x)-left)/dx)-1);
                    int z0 = Mathf.Max(0, Mathf.FloorToInt((Mathf.Min(a.z,b.z,c.z)-bottom)/dz)-1);
                    int x1 = Mathf.Min(nx*Divisions, Mathf.CeilToInt((Mathf.Max(a.x,b.x,c.x)-left)/dx)+1);
                    int z1 = Mathf.Min(nz*Divisions, Mathf.CeilToInt((Mathf.Max(a.z,b.z,c.z)-bottom)/dz)+1);
                    for (int j=z0; j<=z1; ++j)
                        for (int i=x0; i<=x1; ++i)
                        {
                            float x = left + i*dx, z = bottom + j*dz;
                            if (Outside(x,z,a,b) || Outside(x,z,b,c) || Outside(x,z,c,a)) continue;
                            int key = j*stride+i;
                            float limit = a.y + sx*(x-a.x) + sz*(z-a.z);
                            if (!ceiling.TryGetValue(key,out float old) || limit < old) ceiling[key] = limit;
                            if (i<nx*Divisions && j<nz*Divisions) dense[i/Divisions,j/Divisions] = true;
                        }
                }
            }

            // The cell around this vertex extends one step in either direction.
            private bool Outside(float x, float z, Vector3 a, Vector3 b)
            {
                float u = b.x-a.x, v = b.z-a.z;
                return u*(z-a.z) - v*(x-a.x) > Mathf.Abs(u)*dz + Mathf.Abs(v)*dx + .0005f;
            }

            private int Node(int x, int z)
            {
                int key = z*stride + x;
                if (lattice.TryGetValue(key,out int id)) return id;
                float px = left + x*dx, pz = bottom + z*dz;
                float height = owner.GroundAltitude(px,pz);
                if (ceiling.TryGetValue(key,out float limit)) height = Mathf.Min(height,limit);
                lattice.Add(key,id=vertices.Count);
                vertices.Add(new Vector3(px,height+KerbRampBuilder.RunoffHeight,pz));
                return id;
            }

            private void Triangle(int a,int b,int c)
            {
                indices.Add(a);indices.Add(b);indices.Add(c);
            }

            private void Quad(int x,int z,int size)
            {
                int a = Node(x,z), b = Node(x,z+size), c = Node(x+size,z+size), d = Node(x+size,z);
                Triangle(a,b,c); Triangle(a,c,d);
            }

            private bool Fine(int x,int z) => x>=0 && x<nx && z>=0 && z<nz && dense[x,z];

            private void Edge(int center,int x,int z,int u,int v,bool split)
            {
                int last = Node(x,z), step = split ? 1 : Divisions;
                for (int i=step; i<=Divisions; i+=step)
                {
                    int next = Node(x+i*u,z+i*v);
                    Triangle(center,last,next);
                    last = next;
                }
            }

            // Civil paving in Monaco must meet the same triangles as the graded
            // base. Midpoint sampling can miss a crease entirely on a skinny
            // pavement triangle. Clip in XZ, then lift on the supporting plane.
            // The apron geometry used for driving is never modified here.
            private static int ClipEdge(Vector2[] input, int count, Vector2[] output, Vector3 a, Vector3 b)
            {
                if (count < 3) return 0;
                float dx = b.x-a.x, dz = b.z-a.z;
                float Side(Vector2 p) => dz*(p.x-a.x)-dx*(p.y-a.z);
                int written = 0;
                var prev = input[count-1];
                float u = Side(prev);
                for (int j = 0; j < count; ++j)
                {
                    var p = input[j];
                    float v = Side(p);
                    if ((u < 0 && v > 0) || (u > 0 && v < 0))
                        output[written++] = prev+(p-prev)*(u/(u-v));
                    if (v >= 0) output[written++] = p;
                    prev = p;
                    u = v;
                }
                return written;
            }

            internal void Drape(ref Vector3[] points, int[][] surfaces, Vector3 origin)
            {
                var local = new List<Vector3>(points);
                var levels = new float[points.Length];
                for (int i=4; i<points.Length; ++i)
                {
                    var p=points[i];
                    levels[i]=Mathf.Round((p.y-owner.GroundAltitude(p.x+origin.x,p.z+origin.z))*1000)*.001f;
                }
                var shared = new Dictionary<Vector3,int>();
                var first = new Vector2[3];
                var polygon = new Vector2[8];
                var scratch = new Vector2[8];
                int tests=0;
                Vector2 World(int i) => new Vector2(local[i].x+origin.x,local[i].z+origin.z);
                int Index(Vector2 p, Vector3 a, Vector3 normal, float lift)
                {
                    float y = a.y - (normal.x*(p.x-a.x) + normal.z*(p.y-a.z))/normal.y;
                    var q = new Vector3(p.x-origin.x,y+lift-KerbRampBuilder.RunoffHeight,p.y-origin.z);
                    if (shared.TryGetValue(q,out int id)) return id;
                    shared.Add(q, id=local.Count);
                    local.Add(q);
                    return id;
                }
                int Column(float x) => Mathf.Clamp(Mathf.FloorToInt((x-left)/(dx*Divisions)),0,nx-1);
                int Row(float z) => Mathf.Clamp(Mathf.FloorToInt((z-bottom)/(dz*Divisions)),0,nz-1);

                for (int i=1; i<surfaces.Length; ++i)
                {
                    var source=surfaces[i];
                    var result=new List<int>(source.Length);
                    for (int t=0; t<source.Length; t+=3)
                    {
                        int a=source[t],b=source[t+1],c=source[t+2];
                        float level=levels[a];
                        // Only low decals share this datum. Bound work on
                        // unexpected user meshes, keeping their original faces.
                        if (level<.015f || level>.39f || levels[b]!=level || levels[c]!=level ||
                            tests>12000000 || shared.Count>450000)
                        {
                            result.Add(a); result.Add(b); result.Add(c);
                            continue;
                        }
                        first[0]=World(a); first[1]=World(b); first[2]=World(c);
                        var min=Vector2.Min(first[0],Vector2.Min(first[1],first[2]));
                        var max=Vector2.Max(first[0],Vector2.Max(first[1],first[2]));
                        int startX=Column(min.x), endX=Column(max.x);
                        int startZ=Row(min.y), endZ=Row(max.y);
                        int before=result.Count;
                        for (int z=startZ;z<=endZ;++z)
                        for (int x=startX;x<=endX;++x)
                        {
                            int cell=z*nx+x;
                            for (int k=starts[cell];k<starts[cell+1];k+=3)
                            {
                                ++tests;
                                var v=vertices[indices[k]];
                                var w=vertices[indices[k+1]];
                                var u=vertices[indices[k+2]];
                                if ((v.x<min.x && w.x<min.x && u.x<min.x) ||
                                    (v.z<min.y && w.z<min.y && u.z<min.y) ||
                                    (v.x>max.x && w.x>max.x && u.x>max.x) ||
                                    (v.z>max.y && w.z>max.y && u.z>max.y)) continue;
                                int n=ClipEdge(first,3,polygon,v,w);
                                n=ClipEdge(polygon,n,scratch,w,u);
                                n=ClipEdge(scratch,n,polygon,u,v);
                                if (n<3) continue;
                                var normal=Vector3.Cross(w-v,u-v);
                                int start=Index(polygon[0],v,normal,level);
                                int last=Index(polygon[1],v,normal,level);
                                for (int j=2;j<n;++j)
                                {
                                    int next=Index(polygon[j],v,normal,level);
                                    if (start!=last && start!=next && next!=last)
                                    {
                                        result.Add(start); result.Add(last); result.Add(next);
                                    }
                                    last=next;
                                }
                            }
                        }
                        if (result.Count==before) { result.Add(a); result.Add(b); result.Add(c); }
                    }
                    surfaces[i]=result.ToArray();
                }
                FeatureLog.Source.LogInfo("Graded paving detail added "+shared.Count+" shared samples, "+tests+" plane tests");
                points=local.ToArray();
            }

            internal void Write(Mesh mesh)
            {
                const int d = Divisions;
                for (int j=0; j<nz; ++j)
                    for (int i=0; i<nx; ++i)
                    {
                        int x = i*d, z = j*d;
                        starts[j*nx+i] = indices.Count;
                        if (dense[i,j])
                        {
                            for (int k=0; k<d; ++k) for (int l=0; l<d; ++l) Quad(x+l,z+k,1);
                            continue;
                        }
                        bool west = Fine(i-1,j), north = Fine(i,j+1), east = Fine(i+1,j), south = Fine(i,j-1);
                        if (!(west || north || east || south)) { Quad(x,z,d); continue; }
                        int center = Node(x+d/2,z+d/2);
                        Edge(center,x,z,0,1,west);
                        Edge(center,x,z+d,1,0,north);
                        Edge(center,x+d,z+d,0,-1,east);
                        Edge(center,x+d,z,-1,0,south);
                    }
                starts[nx*nz] = indices.Count;
                mesh.Clear();
                mesh.name = "CSE graded runoff";
                if (vertices.Count>65535) mesh.indexFormat = IndexFormat.UInt32;
                mesh.SetVertices(vertices);
                mesh.SetTriangles(indices,0);
            }
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace CircuitSuperExpand.TrackFormat
{
    // Menu artwork only. The live HUD retains its existing raster/projection.
    public static class SelectionMapRaster
    {
        public const int Size = 512;

        // Matches generate_selection_maps.py. The numbered card uses only
        // plan-view geometry. Driving layout and package integrity are separate.
        public static string RouteSha256(TrackData data)
        {
            using (var bytes = new MemoryStream())
            using (var writer = new BinaryWriter(bytes))
            using (var sha = SHA256.Create())
            {
                writer.Write(data.roadWidth);
                writer.Write(data.centreline.Length);
                foreach (var point in data.centreline)
                {
                    writer.Write(point.x == 0f ? 0f : point.x);
                    writer.Write(point.z == 0f ? 0f : point.z);
                }
                writer.Flush();
                bytes.Position = 0;
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            }
        }
        public static byte[] Render(TrackData data)
        {
            var road = RoadRibbonBuilder.Build(data);
            // Match the orientation of generate_selection_maps.py. Unity texture
            // coordinates start at the bottom, so the clockwise turn is (z,-x).
            var line = data.centreline;
            bool rotate = line.Max(p=>p.z)-line.Min(p=>p.z) > 1.3 * (line.Max(p=>p.x)-line.Min(p=>p.x));
            float minX=road.Vertices.Min(p=>p.x),maxX=road.Vertices.Max(p=>p.x);
            float minZ=road.Vertices.Min(p=>p.z),maxZ=road.Vertices.Max(p=>p.z);
            float cx=(minX+maxX)/2,cz=(minZ+maxZ)/2;
            float scale=(Size-32)/Math.Max(maxX-minX,maxZ-minZ);
            var pixels=new byte[Size*Size*4];
            var query=new RoadQuery(road);
            for(int y=0;y<Size;y++)for(int x=0;x<Size;x++)
            {
                if(!query.Contains(new Point3(cx+(x+.5f-Size/2)/scale,0,cz+(y+.5f-Size/2)/scale)))continue;
                if(rotate) Set(pixels,y,Size-1-x,60);
                else Set(pixels,x,y,60);
            }
            Func<Point3,Point3> project=p=>rotate
                ? new Point3((p.z-cz)*scale+Size/2,0,(cx-p.x)*scale+Size/2)
                : new Point3((p.x-cx)*scale+Size/2,0,(p.z-cz)*scale+Size/2);
            for(int i=0;i<road.Vertices.Length;i+=2)
            {
                int next=(i+2)%road.Vertices.Length;
                Stroke(pixels,project(road.Vertices[i]),project(road.Vertices[next]),3.2f,255);
                Stroke(pixels,project(road.Vertices[i+1]),project(road.Vertices[next+1]),3.2f,255);
            }
            return pixels;
        }
        private static void Stroke(byte[] pixels,Point3 a,Point3 b,float width,int alpha)
        {
            float dx=b.x-a.x,dz=b.z-a.z,length=dx*dx+dz*dz;
            int x0=Math.Max(0,(int)Math.Floor(Math.Min(a.x,b.x)-width)),x1=Math.Min(Size-1,(int)Math.Ceiling(Math.Max(a.x,b.x)+width));
            int y0=Math.Max(0,(int)Math.Floor(Math.Min(a.z,b.z)-width)),y1=Math.Min(Size-1,(int)Math.Ceiling(Math.Max(a.z,b.z)+width));
            for(int y=y0;y<=y1;y++)for(int x=x0;x<=x1;x++)
            {
                float t=length==0?0:Math.Max(0,Math.Min(1,((x+.5f-a.x)*dx+(y+.5f-a.z)*dz)/length));
                float px=x+.5f-a.x-t*dx,pz=y+.5f-a.z-t*dz;
                float coverage=Math.Max(0,Math.Min(1,width/2+.5f-(float)Math.Sqrt(px*px+pz*pz)));
                if(coverage>0)Set(pixels,x,y,(byte)Math.Round(alpha*coverage));
            }
        }
        private static void Set(byte[] pixels,int x,int y,byte alpha)
        {
            int i=(y*Size+x)*4;
            pixels[i]=pixels[i+1]=pixels[i+2]=255;pixels[i+3]=Math.Max(pixels[i+3],alpha);
        }
    }
}

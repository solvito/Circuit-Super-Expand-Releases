using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace CircuitSuperExpand.TrackFormat
{
    public sealed class GantryMeshPart
    { public string name; public Point3 color; public Point3[] vertices; public int[] triangles; }
    public sealed class GantryPlacement
    { public Point3 position; public float yaw, spanScale; public string source; }

    // Shared derivation: no authored track fields, package hashes or native race
    // configuration are rewritten. Future package circuits get the same gantry.
    public static class StartLightGantry
    {
        public static GantryMeshPart[] ReadModel()
        {
            using(var input=new MemoryStream(Convert.FromBase64String(StartLightGantryMeshData.Compressed)))
            using(var zip=new GZipStream(input,CompressionMode.Decompress))
            using(var reader=new BinaryReader(zip,Encoding.UTF8))
            {
                if(reader.ReadInt32()!=1)throw new InvalidDataException("Unsupported gantry mesh snapshot.");
                var parts=new GantryMeshPart[reader.ReadInt32()];
                for(int i=0;i<parts.Length;i++)
                {
                    var p=new GantryMeshPart {name=Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32())),color=ReadPoint(reader)};
                    p.vertices=new Point3[reader.ReadInt32()];p.triangles=new int[reader.ReadInt32()];
                    for(int j=0;j<p.vertices.Length;j++)p.vertices[j]=ReadPoint(reader);
                    for(int j=0;j<p.triangles.Length;j++)p.triangles[j]=reader.ReadInt32();
                    parts[i]=p;
                }
                return parts;
            }
        }
        private static Point3 ReadPoint(BinaryReader r){return new Point3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());}
        public static GantryPlacement Place(TrackData track)
        {
            if(track==null||track.checkpoints==null||track.checkpoints.Length==0)throw new ArgumentException("A start checkpoint is required.");
            var marking=track.features==null||track.features.objects==null?null:track.features.objects.FirstOrDefault(o=>o!=null&&o.kind=="native-start-finish");
            var checkpoint=track.checkpoints[0];
            var center=marking==null?new Point3((checkpoint.begin.x+checkpoint.end.x)/2,(checkpoint.begin.y+checkpoint.end.y)/2,(checkpoint.begin.z+checkpoint.end.z)/2):marking.position;
            // Checkpoints can intentionally extend across a parallel pit lane;
            // their midpoint need not be the road center at the start line.
            if(marking==null&&track.centreline!=null&&checkpoint.pointIndex>=0&&checkpoint.pointIndex<track.centreline.Length)center=track.centreline[checkpoint.pointIndex];
            float yaw=marking==null?(float)(Math.Atan2(-(checkpoint.end.z-checkpoint.begin.z),checkpoint.end.x-checkpoint.begin.x)*180/Math.PI):marking.yaw;
            // The model faces +Z. Point it toward the starting grid, independently
            // of the camera, which may view the start from the side.
            double facing=yaw*Math.PI/180;
            if(track.spawns!=null&&track.spawns.Length>0)
            {
                var grid=track.spawns[0].position;
                if((grid.x-center.x)*Math.Sin(facing)+(grid.z-center.z)*Math.Cos(facing)<0)yaw+=180;
            }
            else if(Math.Cos((yaw-track.playerCameraYaw)*Math.PI/180)>0)yaw+=180;
            double angle=yaw*Math.PI/180;
            float half=track.roadWidth/2+1.7f;
            return new GantryPlacement {position=new Point3(center.x-(float)Math.Cos(angle)*half,center.y,center.z+(float)Math.Sin(angle)*half),
                yaw=yaw,spanScale=(track.roadWidth+3.4f)/10.5f,source=marking==null?"checkpoint 0":"native start/finish marking"};
        }
        // CountdownStage has the native 0.5-second fade followed by the native
        // three-second countdown. Green is selected by Racing, never this clock.
        public static int RedColumns(float nativeStageSeconds)
        {return nativeStageSeconds<.5f?0:Math.Min(3,1+(int)(nativeStageSeconds-.5f));}
        public static bool RedColumnLit(int column,int phase)
        {return column>=1&&column<=5&&phase>0&&Math.Min(column,6-column)<=phase;}

        private const string Alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-.'";
        private static readonly string[] Glyphs={
            "01110/10001/10001/11111/10001/10001/10001","11110/10001/10001/11110/10001/10001/11110","01111/10000/10000/10000/10000/10000/01111",
            "11110/10001/10001/10001/10001/10001/11110","11111/10000/10000/11110/10000/10000/11111","11111/10000/10000/11110/10000/10000/10000",
            "01111/10000/10000/10111/10001/10001/01110","10001/10001/10001/11111/10001/10001/10001","11111/00100/00100/00100/00100/00100/11111",
            "00111/00010/00010/00010/10010/10010/01100","10001/10010/10100/11000/10100/10010/10001","10000/10000/10000/10000/10000/10000/11111",
            "10001/11011/10101/10101/10001/10001/10001","10001/11001/10101/10011/10001/10001/10001","01110/10001/10001/10001/10001/10001/01110",
            "11110/10001/10001/11110/10000/10000/10000","01110/10001/10001/10001/10101/10010/01101","11110/10001/10001/11110/10100/10010/10001",
            "01111/10000/10000/01110/00001/00001/11110","11111/00100/00100/00100/00100/00100/00100","10001/10001/10001/10001/10001/10001/01110",
            "10001/10001/10001/10001/10001/01010/00100","10001/10001/10001/10101/10101/10101/01010","10001/10001/01010/00100/01010/10001/10001",
            "10001/10001/01010/00100/00100/00100/00100","11111/00001/00010/00100/01000/10000/11111",
            "01110/10001/10011/10101/11001/10001/01110","00100/01100/00100/00100/00100/00100/01110","01110/10001/00001/00010/00100/01000/11111",
            "11110/00001/00001/01110/00001/00001/11110","00010/00110/01010/10010/11111/00010/00010","11111/10000/10000/11110/00001/00001/11110",
            "01110/10000/10000/11110/10001/10001/01110","11111/00001/00010/00100/01000/01000/01000","01110/10001/10001/01110/10001/10001/01110",
            "01110/10001/10001/01111/00001/00001/01110","00000/00000/00000/11111/00000/00000/00000","00000/00000/00000/00000/00000/00110/00110","00100/00100/00000/00000/00000/00000/00000"};
        public static GantryMeshPart NameBoard(string circuitName)
        {
            if(string.IsNullOrWhiteSpace(circuitName))throw new ArgumentException("The circuit display name is required.");
            string label=new string(circuitName.Normalize(NormalizationForm.FormD).ToUpperInvariant().Where(c=>System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c)!=System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());
            // Fit the whole official name on the existing 4m sign; split near
            // its middle for legible long names without silently truncating it.
            string[] lines={label};
            if(label.Length>16){int split=label.LastIndexOf(' ',Math.Min(label.Length-1,label.Length/2+4));if(split>0)lines=new[]{label.Substring(0,split),label.Substring(split+1)};}
            float cell=Math.Min(.11f,3.65f/Math.Max(1,lines.Max(l=>l.Length)*6-1));
            var verts=new List<Point3>();var triangles=new List<int>();
            for(int line=0;line<lines.Length;line++)
            {
                float left=3.2f-(lines[line].Length*6-1)*cell/2;
                float bottom=6.47f+(lines.Length==1?-.5f*7*cell:(line==0?.06f:-7*cell-.06f));
                for(int letter=0;letter<lines[line].Length;letter++)
                {
                    int glyph=Alphabet.IndexOf(lines[line][letter]);if(glyph<0)continue;
                    var rows=Glyphs[glyph].Split('/');
                    for(int row=0;row<7;row++)for(int col=0;col<5;col++)if(rows[row][col]=='1')
                    {
                        // The display faces local +Z toward the approaching
                        // grid. From that side, screen-right is local -X. Lay
                        // out glyph pixels accordingly, retaining +Z normals.
                        float x=6.4f-(left+(letter*6+col+1)*cell),y=bottom+(6-row)*cell;int n=verts.Count;
                        verts.AddRange(new[]{new Point3(x,y,.84f),new Point3(x+cell,y,.84f),new Point3(x+cell,y+cell,.84f),new Point3(x,y+cell,.84f)});
                        triangles.AddRange(new[]{n,n+1,n+2,n,n+2,n+3});
                    }
                }
            }
            return new GantryMeshPart {name="Circuit name - "+circuitName,color=new Point3(.92f,.94f,.90f),vertices=verts.ToArray(),triangles=triangles.ToArray()};
        }
    }
}

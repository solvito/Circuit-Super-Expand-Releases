using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal sealed partial class ExteriorScenery
    {
        // Share the exact centre spot and pitch orientation with the welcome camera.
        // A missing or incompatible exterior leaves the normal circuit preview intact.
        internal const string StadiumMarker = "La Diez centre spot";

        private void MarkStadium()
        {
            var marker = new GameObject(StadiumMarker).transform;
            marker.SetParent(site, false);
            marker.localPosition = origin;
            marker.localRotation = orient;
        }

        // Static, palette-batched sculpture, spectator sections and six-a-side game.
        // The placement is the centre spot. Local +Z points away from the track.
        private sealed class LaDiez
        {
            private const string Navy = "09213F", Deep = "102D51", Blue = "4AB7F0", Sky = "73CEF9",
                Ivory = "FFFDF3", Gold = "FFC032", White = "FFFFFF";
            private readonly ExteriorScenery site;
            private Vector3 offset;
            private Quaternion rotation = Quaternion.identity;
            private float scale = 1f;

            internal LaDiez(ExteriorScenery site) { this.site = site; }

            internal void Build()
            {
                // Keep the pitch and the far-side landmark independently cullable.
                site.FlushShapes();
                Pitch();
                Match();
                Touchline();
                SupportersCrest();
                site.FlushShapes();
                Shirt();
                site.FlushShapes();
                site.MarkStadium();
            }

            private Vector3 Local(Vector3 point) => offset + rotation * (point * scale);

            private void Group(Vector3 translation, Quaternion orientation, Action draw, float size = 1)
            {
                var savedOffset = offset;
                var savedRotation = rotation;
                var savedScale = scale;
                offset = Local(translation);
                rotation *= orientation;
                scale *= size;
                draw();
                offset = savedOffset;
                rotation = savedRotation;
                scale = savedScale;
            }

            private void Box(float x, float y, float z, float w, float h, float d, string color, float yaw = 0)
            {
                var orientation = yaw == 0 ? rotation : rotation * Yaw(yaw);
                site.Block(Local(P(x, y, z)), P(w, h, d) * scale, orientation, color);
            }

            private void Beam(Vector3 a, Vector3 b, float width, string color)
            {
                site.Beam(Local(a), Local(b), width * scale, color);
            }

            private void Triangle(Vector3 a, Vector3 b, Vector3 c, string color, bool two = false)
            {
                if (Vector3.Cross(b - a, c - a).sqrMagnitude < 1e-15f) return;
                if (site.positions.Count + 6 > VertexLimit) site.FlushShapes();
                var tint = site.Swatch(color);
                a = site.origin + site.orient * Local(a);
                b = site.origin + site.orient * Local(b);
                c = site.origin + site.orient * Local(c);
                void Vertex(Vector3 p)
                {
                    site.indices.Add(site.positions.Count);
                    site.positions.Add(p);
                    site.uv.Add(tint);
                }
                Vertex(a); Vertex(b); Vertex(c);
                if (two) { Vertex(c); Vertex(b); Vertex(a); }
            }

            private void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, string color)
            {
                Triangle(a, b, c, color, true);
                Triangle(a, c, d, color, true);
            }

            // Unit facets are shared across all heads, bushes, and other small details.
            // The smallest details only need an octahedron at the driving camera scale.
            private static readonly Vector3[] unitOrb = OrbFaces(6, 3);
            private static readonly Vector3[] smallOrb = OrbFaces(4, 2);

            private static Vector3[] OrbFaces(int slices, int bands)
            {
                Vector3 Unit(int i, int j)
                {
                    if (j == 0) return Vector3.up;
                    if (j == bands) return Vector3.down;
                    float t = i % slices * 2f * Mathf.PI / slices, u = j * Mathf.PI / bands;
                    return P(Mathf.Sin(u) * Mathf.Cos(t), Mathf.Cos(u), Mathf.Sin(u) * Mathf.Sin(t));
                }
                var faces = new List<Vector3>();
                for (int i = 0; i < slices; i++)
                    for (int j = 0; j < bands; j++)
                    {
                        var a = Unit(i, j); var b = Unit(i + 1, j);
                        var c = Unit(i + 1, j + 1); var d = Unit(i, j + 1);
                        if (j > 0) { faces.Add(a); faces.Add(b); faces.Add(c); }
                        if (j < bands - 1) { faces.Add(a); faces.Add(c); faces.Add(d); }
                    }
                return faces.ToArray();
            }

            private void Orb(float x, float y, float z, float w, float h, float d, string color)
            {
                var points = w < .2f ? smallOrb : unitOrb;
                if (site.positions.Count + points.Length > VertexLimit) site.FlushShapes();
                var uv = site.Swatch(color);
                var center = site.origin + site.orient * Local(P(x, y, z));
                var q = site.orient * rotation;
                var radius = P(w, h, d) * (.5f * scale);
                foreach (var p in points)
                {
                    site.indices.Add(site.positions.Count);
                    site.positions.Add(center + q * Vector3.Scale(p, radius));
                    site.uv.Add(uv);
                }
            }

            // The touchlines run parallel to the circuit, with the stand on the +Z side.
            private const float FieldTurf = .08f;
            private const float FieldPaint = FieldTurf + .012f;
            private const float FieldLine = .13f;
            private const string FieldWhite = "F9FFED";

            private void Pitch()
            {
                // Leave room outside both goal lines for the back of each net.
                Box(0, .02f, 0, 33.6f, .04f, 19.6f, "317C4C");
                for (int i = 0; i < 10; ++i)
                {
                    float left = i == 0 ? -16.58f : -15f + 3f * i;
                    float right = i == 9 ? 16.58f : -12f + 3f * i;
                    Box((left + right) * .5f, .06f, 0, right - left, .04f, 19.16f,
                        (i & 1) == 0 ? "58AC63" : "65B96D");
                }

                FieldStripe(0, 0, FieldLine, 18);
                FieldArc(0, 0, 2.65f, 0, Mathf.PI * 2, 64);
                FieldSpot(0, 0);
                for (int end = -1; end <= 1; end += 2)
                {
                    FieldStripe(0, end * 9, 30 + FieldLine, FieldLine);
                    FieldStripe(end * 15, 0, FieldLine, 18);
                    FieldArea(end, 4.75f, 10.6f);
                    FieldArea(end, 1.8f, 6.7f);
                    FieldSpot(end * 11.75f, 0);

                    // Each penalty arc stops precisely at the penalty area.
                    float middle = end > 0 ? Mathf.PI : 0;
                    float angle = Mathf.Acos(1.5f / 2.65f);
                    FieldArc(end * 11.75f, 0, 2.65f, middle - angle, middle + angle, 24);
                    for (int side = -1; side <= 1; side += 2)
                    {
                        float start = middle + (end == side ? 0 : -.5f * Mathf.PI);
                        FieldArc(end * 15, side * 9, .55f, start, start + .5f * Mathf.PI, 10);
                        FieldFlag(end, side);
                    }
                    FieldGoal(end);
                }
            }

            private void FieldStripe(float x, float z, float w, float d)
            {
                float a = x - w * .5f, b = x + w * .5f;
                float c = z - d * .5f, e = z + d * .5f;
                Quad(P(a, FieldPaint, c), P(a, FieldPaint, e),
                     P(b, FieldPaint, e), P(b, FieldPaint, c), FieldWhite);
            }

            private void FieldArea(int end, float depth, float span)
            {
                FieldStripe(end * (15 - depth), 0, FieldLine, span + FieldLine);
                for (int side = -1; side <= 1; side += 2)
                    FieldStripe(end * (15 - depth * .5f), side * span * .5f, depth, FieldLine);
            }

            private void FieldArc(float x, float z, float radius, float start, float finish, int steps)
            {
                Vector3 center = P(x, FieldPaint, z);
                float inner = radius - FieldLine * .5f, outer = radius + FieldLine * .5f;
                Vector3 before = P(Mathf.Cos(start), 0, Mathf.Sin(start));
                for (int i = 1; i <= steps; ++i)
                {
                    float angle = Mathf.Lerp(start, finish, (float)i / steps);
                    Vector3 after = P(Mathf.Cos(angle), 0, Mathf.Sin(angle));
                    Quad(center + before * inner, center + after * inner,
                         center + after * outer, center + before * outer, FieldWhite);
                    before = after;
                }
            }

            private void FieldSpot(float x, float z)
            {
                // An octagon in three quads reads as a round spot at race camera scale.
                const float r = .165f, a = .068f;
                FieldStripe(x, z, 2 * a, 2 * r);
                for (int side = -1; side <= 1; side += 2)
                    Quad(P(x + side * a, FieldPaint, z - r), P(x + side * a, FieldPaint, z + r),
                         P(x + side * r, FieldPaint, z + a), P(x + side * r, FieldPaint, z - a), FieldWhite);
            }

            private void FieldFlag(int end, int side)
            {
                float x = end * 15.08f, z = side * 9.08f;
                Box(x, FieldTurf + .82f, z, .065f, 1.64f, .065f, "FFFFFF");
                Box(x, FieldTurf + 1.66f, z, .09f, .075f, .09f, "FFCE54");
                // Fold each of the three horizontal bands outwards, clear of the pitch.
                for (int i = 0; i < 3; ++i)
                {
                    float y = FieldTurf + 1.6f - i * .145f;
                    string stripe = i == 1 ? "FFFFFF" : "49BCEF";
                    Vector3 a = P(x, y, z);
                    Vector3 b = P(x + end * .37f, y - .02f, z + .12f);
                    Vector3 c = P(x + end * .72f, y - .085f, z + .035f);
                    Vector3 down = P(0, -.145f, 0);
                    Quad(a, b, b + down, a + down, stripe);
                    Quad(b, c, c + down, b + down, stripe);
                }
            }

            private void FieldGoal(int end)
            {
                const float half = 2.1f, post = .145f, twine = .034f;
                const string frame = "FFFFFF", net = "E1F3F8", brace = "B8DAE7";
                float x = 15 * end, roof = 15.8f * end, back = 16.48f * end;
                float low = FieldTurf + .045f, high = FieldTurf + 2.15f;

                // The goal mouth is open. The net wraps over the roof and rakes back to the ground.
                Box(x, high, 0, post, post, 2 * half + post, frame);
                Beam(P(roof, high, -half), P(roof, high, half), .075f, brace);
                Beam(P(back, low, -half), P(back, low, half), .085f, brace);
                for (int i = 1; i < 18; ++i)
                {
                    float z = Mathf.Lerp(-half, half, i / 18f);
                    Beam(P(x, high, z), P(roof, high, z), twine, net);
                    Beam(P(roof, high, z), P(back, low, z), twine, net);
                }
                for (int i = 1; i < 3; ++i)
                {
                    float u = Mathf.Lerp(x, roof, i / 3f);
                    Beam(P(u, high, -half), P(u, high, half), twine, net);
                }
                for (int i = 1; i < 9; ++i)
                {
                    float u = Mathf.Lerp(back, roof, i / 9f), y = Mathf.Lerp(low, high, i / 9f);
                    Beam(P(u, y, -half), P(u, y, half), twine, net);
                    for (int side = -1; side <= 1; side += 2)
                        Beam(P(x, y, side * half), P(u, y, side * half), twine, net);
                }
                for (int side = -1; side <= 1; side += 2)
                {
                    float z = side * half;
                    Box(x, (high + FieldTurf) * .5f, z, post, high - FieldTurf, post, frame);
                    Beam(P(x, high, z), P(roof, high, z), .095f, frame);
                    Beam(P(roof, high, z), P(back, low, z), .085f, brace);
                    Beam(P(back, low, z), P(x, low, z), .09f, frame);
                    for (int i = 1; i < 5; ++i)
                        Beam(P(Mathf.Lerp(x, back, i / 5f), low, z),
                             P(Mathf.Lerp(x, roof, i / 5f), high, z), twine, net);
                }
            }

            private void Touchline()
            {
                // A low spectator rail and a break in the middle to reach the touchline.
                Box(0, .018f, -11.36f, 30.6f, .036f, 2.62f, "BD916B");
                Box(0, .044f, -12.61f, 30.6f, .056f, .13f, "F7D8A1");
                Box(0, .039f, -10.06f, 30.6f, .052f, .09f, "E5C089");
                for (int k = -1; k <= 1; k += 2)
                {
                    for (int j = 0; j < 6; j++)
                    {
                        float x = k * (2.4f + j * 2.48f);
                        Box(x, .546f, -10.49f, .113f, 1.092f, .133f, "566476");
                        if (j < 5)
                        {
                            for (int rung = 0; rung < 2; rung++)
                                Box(x + k * 1.24f, .47f + rung * .55f, -10.49f, 2.48f, .077f, .094f, "E8EFF2");
                            if (j % 2 == 0) for (int s = 0; s < 3; s++)
                                    Box(x + k * 1.24f, .85f - s * .23f, -10.555f, 2.31f, .23f, .035f, s == 1 ? White : Blue);
                        }
                    }
                    Group(P(k * 8.25f, .054f, -11.56f), Yaw(180), () =>
                    {
                        for (int j = 0; j < 10; j++)
                        {
                            if (j == 2 || j == 6) continue;
                            Fan((j - 4.5f) * 1.075f, 0, Mathf.Sin(j * 11 + k) * .31f, 147 + j * 37 + k);
                        }
                    });
                    for (int i = 0; i < 3; i++)
                    {
                        Box(k * (4.4f + i * 4.0f), .19f, -13.18f, 2.7f, .38f, .76f, "935C36");
                        Box(k * (4.4f + i * 4.0f), .38f, -13.18f, 2.82f, .1f, .84f, "D49756");
                        for (int n = 0; n < 4; n++)
                        {
                            float x = k * (3.43f + i * 4.0f + .64f * n);
                            Orb(x, .56f, -13.16f, .91f, .59f + .21f * Mathf.Sin(i + 2 * n), .8f, n % 2 == 0 ? "699C43" : "92B649");
                            for (int j = 0; j < 4; j++)
                                Orb(x + .29f * Mathf.Cos(j * 4), .80f + .08f * Mathf.Sin(i + n * 2), -13.14f + .23f * Mathf.Sin(j * 4), .16f, .14f, .16f, i == 1 ? "FFFDDD" : "FFBB1E");
                        }
                    }
                }
            }

            // The local forward axis is -Z. The positive lateral axis is the player's left.
            private string TeamSkin(int n)
            {
                switch (n % 5)
                {
                    case 0: return "A75E3D";
                    case 1: return "E8A36C";
                    case 2: return "F3BC90";
                    case 3: return "78402E";
                    default: return "C87B51";
                }
            }

            private void TeamHead(Vector3 p, Vector3 side, Vector3 front, float yaw, string skin, int n)
            {
                string hair = n % 7 == 0 ? "DEA04A" : n % 3 == 1 ? "67392B" : "291F26";
                Vector3 h = p + front * .034f;
                Orb(h.x, h.y, h.z, .392f, .419f, .386f, skin);
                Vector3 crown = h - front * .028f;
                Orb(crown.x, crown.y + .119f, crown.z, .412f, n % 4 == 1 ? .24f : .211f, .403f, hair);
                Vector3 back = h - front * .148f;
                Box(back.x, back.y + .016f, back.z, .289f, .213f, .103f, hair, yaw);
                if (n % 4 == 2)
                {
                    Vector3 fringe = h + front * .129f + side * .052f;
                    Box(fringe.x, fringe.y + .104f, fringe.z, .208f, .092f, .102f, hair, yaw);
                }
                if (front.z < .1f)
                    for (int s = -1; s <= 1; s += 2)
                    {
                        Vector3 eye = h + front * .167f + side * (s * .073f);
                        Box(eye.x, eye.y - .014f, eye.z, .034f, .046f, .037f, "342330", yaw);
                    }
            }

            private void TeamShirt(Vector3 p, Vector3 side, Vector3 front, float yaw,
                                   string cloth, string trim, string skin, bool stripes)
            {
                Box(p.x, p.y + .815f, p.z, .392f, .429f, .263f, cloth, yaw);
                if (stripes)
                    for (int s = -1; s <= 1; s += 2)
                    {
                        Vector3 stripe = p + side * (.087f * s);
                        Box(stripe.x, stripe.y + .815f, stripe.z, .089f, .434f, .270f, "FFFDF5", yaw);
                    }
                Box(p.x, p.y + 1.039f, p.z, .218f, .033f, .223f, trim, yaw);
                Box(p.x, p.y + 1.075f, p.z, .14f, .088f, .14f, skin, yaw);
            }

            private void TeamArm(Vector3 a, Vector3 elbow, Vector3 fist, string cloth, string skin, string hand)
            {
                Vector3 cuff = Vector3.Lerp(a, elbow, .69f);
                Beam(a, cuff, .143f, cloth);
                Beam(cuff, elbow, .099f, skin);
                Beam(elbow, fist, .091f, skin);
                Orb(fist.x, fist.y, fist.z, .118f, .128f, .12f, hand);
            }

            private void TeamPlayer(float x, float z, float yaw, float stride, int n, bool home, bool keeper = false)
            {
                Vector3 ground = P(x, .08f, z);
                Quaternion rot = Quaternion.Euler(0, yaw, 0);
                Vector3 side = rot * Vector3.right, front = rot * Vector3.back, up = Vector3.up;
                string skin = TeamSkin(n);
                string shirt = keeper ? (home ? "10AC77" : "FFC129") : (home ? "51B6ED" : "DD2433");
                string shorts = keeper ? "233449" : (home ? "142941" : "FFF3DC");
                string sock = keeper ? shirt : (home ? "FCFCF6" : "C21C33");
                string boots = n % 3 == 2 ? "FF6435" : "1C2439";
                bool shot = stride > 1.3f;
                Vector3 body = ground + front * (shot ? .005f : .047f);
                Box(x, ground.y + .57f, z, .387f, .17f, .274f, shorts, yaw);
                TeamShirt(body, side, front, yaw, shirt, home ? "1E3B5B" : "FBF1D6", skin, home && !keeper);
                TeamHead(body + up * 1.212f + front * .032f, side, front, yaw, skin, n);
                for (int s = -1; s <= 1; s += 2)
                {
                    Vector3 lateral = side * s;
                    float swing = Mathf.Clamp(stride, -1f, 1f) * s;
                    Vector3 hip = ground + lateral * .101f + up * .57f;
                    Vector3 knee = ground + lateral * (keeper ? .228f : .127f) + up * .334f + front * (.087f + .135f * swing);
                    Vector3 foot = ground + lateral * (keeper ? .34f : .149f)
                                 + up * (.084f + Mathf.Max(0f, -swing - .47f) * .178f) + front * (.283f * swing);
                    if (shot)
                    {
                        knee = ground + lateral * .131f + up * .35f + front * (s > 0 ? .313f : .043f);
                        foot = ground + lateral * .148f + up * (s > 0 ? .142f : .084f) + front * (s > 0 ? .515f : -.059f);
                    }
                    Vector3 hem = Vector3.Lerp(hip, knee, .535f);
                    Beam(hip, hem, .179f, shorts);
                    Beam(hem, knee, .128f, skin);
                    Beam(knee, foot, .108f, sock);
                    Vector3 toe = foot + front * .046f;
                    Box(toe.x, toe.y - .032f, toe.z, .134f, .104f, .224f, boots, yaw);
                    Vector3 shoulder = body + up * .96f + lateral * .181f;
                    Vector3 elbow = shoulder + lateral * .099f - up * .187f + front * (-.148f * swing);
                    Vector3 hand = elbow + front * (.1f - .106f * swing) + up * (-.108f - .117f * swing);
                    if (keeper || shot)
                    {
                        elbow = shoulder + lateral * .212f + up * (keeper ? -.073f : .038f * s);
                        hand = elbow + lateral * .147f + front * (keeper ? .18f : -.121f * s) + up * (keeper ? .071f : -.096f);
                    }
                    TeamArm(shoulder, elbow, hand, shirt, skin, keeper ? "FFFDF2" : skin);
                }
                if (shot)
                {
                    Vector3 ball = ground + side * .148f + front * .797f + up * .139f;
                    Orb(ball.x, ball.y, ball.z, .278f, .278f, .278f, "FFFFF9");
                    Orb(ball.x, ball.y + .11f, ball.z - .044f, .102f, .058f, .096f, "182638");
                    Orb(ball.x - .067f, ball.y - .011f, ball.z - .103f, .079f, .088f, .068f, "182638");
                    Orb(ball.x + .111f, ball.y + .023f, ball.z, .07f, .094f, .09f, "182638");
                }
            }

            private void Match()
            {
                // Six a side. The forward strikes left-footed toward the right goal.
                TeamPlayer(-13.36f, -.34f, -91f, 0, 2, true, true);
                TeamPlayer(-9.37f, -4.16f, -109f, .34f, 4, true);
                TeamPlayer(-6.19f, 5.27f, -65f, -.73f, 7, true);
                TeamPlayer(-.48f, -1.38f, -95f, .87f, 5, true);
                TeamPlayer(4.23f, 5.52f, -43f, -.93f, 11, true);
                TeamPlayer(7.15f, -1.38f, -101f, 1.5f, 12, true);
                TeamPlayer(-7.89f, .36f, -85f, -.33f, 1, false);
                TeamPlayer(-3.12f, -5.97f, -117f, .87f, 3, false);
                TeamPlayer(1.73f, 2.43f, -59f, -.78f, 8, false);
                TeamPlayer(8.74f, 3.09f, 17f, .92f, 10, false);
                TeamPlayer(10.08f, -3.23f, 128f, -.89f, 14, false);
                TeamPlayer(13.39f, -.48f, 84f, 0, 9, false, true);
            }

            private void Fan(float x, float y, float z, int seed)
            {
                int n = (seed & 65535) * 37 + 11;
                int pose = (n + n / 11) % 7;
                float yaw = (n % 25) - 12f;
                Quaternion rot = Quaternion.Euler(0f, yaw, 0f);
                Vector3 side = rot * Vector3.right, front = rot * Vector3.back, up = Vector3.up;
                Vector3 p = P(x, y, z);
                string skin = TeamSkin(n / 2);
                string shirt = n % 8 == 1 ? "153769" : n % 4 == 2 ? "FFFDF1" : "52BBF6";
                string pants = n % 3 == 0 ? "44668D" : "1E2B42";
                bool scarf = pose == 0;
                TeamShirt(p, side, front, yaw, shirt, "162E53", skin, n % 2 == 1 && shirt != "153769");
                TeamHead(p + up * 1.222f, side, front, yaw, skin, n / 3);
                Box(x, y + .563f, z, .381f, .166f, .262f, pants, yaw);
                for (int s = -1; s <= 1; s += 2)
                {
                    Vector3 lateral = side * s;
                    Vector3 foot = p + lateral * .128f + up * .083f + front * (.037f * s);
                    Beam(p + lateral * .097f + up * .566f, foot, .14f, pants);
                    Vector3 shoe = foot + front * .039f;
                    Box(shoe.x, shoe.y - .038f, shoe.z, .15f, .09f, .232f, "F5EADB", yaw);
                    Vector3 shoulder = p + up * .952f + lateral * .178f;
                    Vector3 elbow, fist;
                    if (scarf || pose == 1 || pose == 2 || (pose == 3 && s < 0) || (pose == 4 && s > 0))
                    {
                        elbow = shoulder + lateral * .138f + up * .223f;
                        fist = elbow + lateral * (scarf ? .045f : .087f) + up * (scarf ? .295f : .21f) + front * .053f;
                    }
                    else if (pose == 5)
                    {
                        elbow = shoulder + front * .194f - up * .134f;
                        fist = p + lateral * .059f + front * .308f + up * 1.004f;
                    }
                    else
                    {
                        elbow = shoulder + lateral * .093f - up * .207f;
                        fist = elbow + front * .129f - up * .178f;
                    }
                    TeamArm(shoulder, elbow, fist, shirt, skin, skin);
                    if (scarf)
                    {
                        Vector3 end = p + lateral * .439f + front * .078f + up * 1.433f;
                        Box(end.x, end.y, end.z, .087f, .266f, .055f, "45B6FA", yaw);
                    }
                }
                if (scarf)
                {
                    Vector3 band = p + front * .077f + up * 1.527f;
                    Box(band.x, band.y, band.z, .952f, .119f, .052f, "45B6FA", yaw);
                    Box(band.x, band.y, band.z, .954f, .048f, .058f, "FFFBF4", yaw);
                }
            }

            // Closed x/y contours. Each horizontal slice yields one or more trapezoids.
            // This also cuts out counterforms on both sides of the freestanding letters.
            private void Panel(string paint, string side, float face, float depth, params Vector2[][] profiles)
            {
                var levels = profiles.SelectMany(p => p).Select(p => p.y).Distinct().OrderBy(y => y).ToArray();
                var edges = new List<Vector2[]>();
                foreach (var path in profiles) for (int i = 0; i < path.Length; i++)
                    {
                        var a = path[i]; var b = path[(i + 1) % path.Length];
                        if (depth > 0) Quad(P(a.x, a.y, face), P(b.x, b.y, face), P(b.x, b.y, face + depth), P(a.x, a.y, face + depth), side);
                        if (a.y != b.y) edges.Add(new[] { a, b });
                    }
                for (int j = 1; j < levels.Length; j++)
                {
                    float y0 = levels[j - 1], y1 = levels[j], mid = (y0 + y1) * .5f;
                    float AtY(Vector2[] seg, float y) => seg[0].x + (seg[1].x - seg[0].x) * ((y - seg[0].y) / (seg[1].y - seg[0].y));
                    var slice = edges.Where(t => (t[0].y > mid) != (t[1].y > mid)).OrderBy(t => AtY(t, mid)).ToArray();
                    for (int k = 0; k < slice.Length; k += 2)
                    {
                        var l = slice[k]; var r = slice[k + 1];
                        float lx = AtY(l, y0), rx = AtY(r, y0), lt = AtY(l, y1), rt = AtY(r, y1);
                        void Draw(float f, string c)
                        {
                            Quad(P(lx, y0, f), P(lt, y1, f), P(rt, y1, f), P(rx, y0, f), c);
                        }
                        Draw(face, paint);
                        if (depth > 0) Draw(face + depth, side);
                    }
                }
            }
            private Vector2[] Outline(params float[] p)
            {
                var poly = new Vector2[p.Length / 2];
                for (int i = 0; i < poly.Length; i++) poly[i] = new Vector2(p[i * 2], p[i * 2 + 1]);
                return poly;
            }
            private Vector2[][] Varsity(char c)
            {
                Vector2[] Loop(float l, float b, float r, float t, float m) => Outline(l + m, b, r - m, b, r, b + m, r, t - m, r - m, t, l + m, t, l, t - m, l, b + m);
                var outer = Loop(0, 0, 10, 12, 1.65f);
                var low = Loop(3, 2.25f, 7, 4.98f, .46f); var high = Loop(3, 7.02f, 7, 9.75f, .46f);
                switch (c)
                {
                    case 'M': return new[] { Outline(0, 0, 0, 12, 3.1f, 12, 5, 7.1f, 6.9f, 12, 10, 12, 10, 0, 7.2f, 0, 7.2f, 6.7f, 5.6f, 2.7f, 4.4f, 2.7f, 2.8f, 6.7f, 2.8f, 0) };
                    case 'E': return new[] { Outline(0, 0, 0, 12, 10, 12, 10, 9.4f, 3.2f, 9.4f, 3.2f, 7.2f, 8.8f, 7.2f, 8.8f, 4.9f, 3.2f, 4.9f, 3.2f, 2.6f, 10, 2.6f, 10, 0) };
                    case 'S': return new[] { Outline(0, 1.6f, 0, 3.65f, 3.1f, 3.65f, 3.1f, 2.5f, 6.9f, 2.5f, 6.9f, 4.8f, 1.6f, 4.8f, 0, 6.4f, 0, 10.4f, 1.6f, 12, 8.4f, 12, 10, 10.4f, 10, 8.45f, 6.9f, 8.45f, 6.9f, 9.5f, 3.1f, 9.5f, 3.1f, 7.2f, 8.4f, 7.2f, 10, 5.6f, 10, 1.6f, 8.4f, 0, 1.6f, 0) };
                    case 'I': return new[] { Outline(0, 0, 0, 12, 10, 12, 10, 0) };
                    case '1': return new[] { Outline(0, 7.7f, 0, 10.25f, 5, 12, 10, 12, 10, 0, 4.2f, 0, 4.2f, 9) };
                    case '0': return new[] { outer, Loop(3, 2.4f, 7, 9.6f, .53f) };
                    case '2': return new[] { Outline(0, 0, 0, 5.45f, 1.65f, 7.1f, 6.85f, 7.1f, 6.85f, 9.5f, 3.1f, 9.5f, 3.1f, 8.3f, 0, 8.3f, 0, 10.45f, 1.55f, 12, 8.45f, 12, 10, 10.45f, 10, 6.35f, 8.35f, 4.7f, 3.15f, 4.7f, 3.15f, 2.5f, 10, 2.5f, 10, 0) };
                    case '6': return new[] { Outline(0, 1.6f, 0, 10.4f, 1.6f, 12, 8.4f, 12, 10, 10.4f, 10, 8.5f, 7, 8.5f, 7, 9.6f, 3, 9.6f, 3, 7.15f, 8.4f, 7.15f, 10, 5.55f, 10, 1.6f, 8.4f, 0, 1.6f, 0), low };
                    case '7': return new[] { Outline(0, 12, 10, 12, 10, 9.4f, 5.3f, 0, 1.6f, 0, 6.55f, 9.4f, 0, 9.4f) };
                    case '8': return new[] { Outline(0, 1.6f, 0, 5, 1.25f, 6, 0, 7, 0, 10.4f, 1.6f, 12, 8.4f, 12, 10, 10.4f, 10, 7, 8.75f, 6, 10, 5, 10, 1.6f, 8.4f, 0, 1.6f, 0), low, high };
                    case '9': return new[] { Outline(0, 1.6f, 0, 3.5f, 3, 3.5f, 3, 2.4f, 7, 2.4f, 7, 4.85f, 1.6f, 4.85f, 0, 6.45f, 0, 10.4f, 1.6f, 12, 8.4f, 12, 10, 10.4f, 10, 1.6f, 8.4f, 0, 1.6f, 0), high };
                    default: throw new Exception("Missing label glyph " + c);
                }
            }
            private void Word(string text, float x, float y, float z, float w, float h, string color, float depth = .04f, string side = Navy)
            {
                float Width(char c) => c == '1' ? .55f : c == 'I' ? .36f : c == 'M' ? 1.22f : 1f;
                const float space = .16f;
                var s = w / (text.Sum(Width) + (text.Length - 1) * space);
                float left = x - w * .5f;
                foreach (char c in text)
                {
                    float cw = Width(c) * s;
                    var paths = Varsity(c).Select(line => line.Select(v => new Vector2(left + v.x * cw * .1f, y + v.y * h / 12)).ToArray()).ToArray();
                    Panel(color, side, z, depth, paths);
                    left += cw + s * space;
                }
            }
            private void Star(float x, float y, float z, float r)
            {
                Vector3 Vertex(int i, float mult, float dz)
                {
                    float a = i * (Mathf.PI / 5), m = r * ((i & 1) == 0 ? 1 : .475f) * mult;
                    return P(x + Mathf.Sin(a) * m, y + Mathf.Cos(a) * m, z + dz * r);
                }
                for (int i = 0; i < 10; i++)
                {
                    var a = Vertex(i, 1, .04f); var b = Vertex(i + 1, 1, .04f);
                    var c = Vertex(i, .885f, -.05f); var d = Vertex(i + 1, .885f, -.05f);
                    string t = (i % 2 == 0) ? "FFBE16" : "FFE969";
                    Triangle(P(x, y, z - r * .295f), c, d, t, true);
                    Quad(a, b, d, c, (i % 2 == 0) ? "F49A0C" : "FFF4A3");
                    Quad(a, b, Vertex(i + 1, 1, .24f), Vertex(i, 1, .24f), "BB660D");
                    Triangle(P(x, y, z + r * .24f), Vertex(i, 1, .24f), Vertex(i + 1, 1, .24f), "F2A119", true);
                }
            }

            private readonly string[] wins = { "1978", "1986", "2022" };
            private void SupportersCrest()
            {
                // The pitch-side crest turns towards the driving camera.
                Group(P(2.37f, .38f, -14.08f), Quaternion.Euler(0, -90, 0), () =>
                {
                    Box(0, -.26f, 2.94f, 6.08f, .40f, 6.09f, Deep);
                    Box(0, -.05f, 2.94f, 5.94f, .075f, 5.95f, "43799C");
                    for (int s = -1; s <= 1; s += 2)
                    {
                        Box(s * 1.5f, .40f, 5.41f, .24f, .90f, .27f, Deep);
                        Beam(P(s * 1.50f, 0, .44f), P(s * 1.5f, .81f, 5.41f), .18f, Deep);
                    }
                    Group(Vector3.zero, Quaternion.Euler(80, 0, 0), () =>
                    {
                        Panel(Navy, Deep, 0, .23f, Outline(-.1f, 0, -2.83f, 1, -2.83f, 5.59f, -2.52f, 5.9f, 2.52f, 5.9f, 2.83f, 5.59f, 2.83f, 1, .1f, 0));
                        Panel(Gold, Gold, -.027f, .03f, Outline(0, .18f, -2.66f, 1.13f, -2.66f, 4.24f, 2.66f, 4.24f, 2.66f, 1.13f));
                        Panel(Ivory, White, -.058f, .023f, Outline(0, .32f, -2.54f, 1.22f, -2.54f, 4.10f, 2.54f, 4.10f, 2.54f, 1.22f));
                        for (int s = -1; s <= 1; s += 2)
                            Panel(Blue, Blue, -.081f, 0, Outline(.89f * s, .66f, 2.05f * s, 1.07f, 2.05f * s, 4.10f, .89f * s, 4.10f));
                        Word("MESSI", 0, 3.09f, -.139f, 3.68f, .78f, Navy);
                        Word("10", -.05f, .88f, -.139f, 2.16f, 1.96f, Navy);
                        for (int i = -1; i <= 1; i++) Star(1.62f * i, 5.02f + ((i == 0) ? .11f : 0), -.18f, .765f);
                    });
                }, .81f);
            }

            private void Banner(float x, float y, float z, int side, float scale = 1)
            {
                float span = 3f * scale, height = 1.72f * scale;
                Box(x, y * .5f, z, .093f, y, .093f, "E3EDF0");
                Orb(x, y + .08f, z, .23f, .23f, .23f, Gold);
                Vector3 Wave(float t, float v) => P(x + side * span * t, y - .12f - v * height - .21f * t + .11f * Mathf.Sin(t * 5.7f), z + .33f * Mathf.Sin(t * 6.3f));
                for (int i = 0; i < 10; i++) for (int j = 0; j < 3; j++)
                    {
                        float u = i / 10f, v = j / 3f;
                        Quad(Wave(u, v), Wave(u + .1f, v), Wave(u + .1f, v + 1 / 3f), Wave(u, v + 1 / 3f), j == 1 ? White : "51BBFB");
                    }
                var sun = Wave(.5f, .5f);
                Orb(sun.x, sun.y, sun.z, .36f * scale, .37f * scale, .21f * scale, "FFB922");
            }
            private void Bleachers(float x, float z, int cols, int rows, int seed, float step = .7f)
            {
                float w = cols * 1.025f + .26f;
                Box(x, .13f, z + rows * .5f, w + .21f, .26f, rows + .18f, Deep);
                for (int j = 0; j < rows; j++)
                {
                    float h = j * step + .55f;
                    Box(x, h * .5f, z + j + .5f, w, h, 1, (j % 2 == 0) ? Blue : Ivory);
                    Box(x, h - .08f, z + j + .47f, w + .035f, .14f, 1.02f, Ivory);
                    for (int k = 0; k < cols; k++)
                    {
                        int id = seed + j * 73 + k * 97 + 3 * j * k;
                        Fan(x + (k - (cols - 1) * .5f) * 1.025f, h, z + j + .51f + .09f * Mathf.Sin(1.6f * id), id);
                    }
                }
                for (int side = -1; side <= 1; side += 2)
                {
                    float xx = x + side * w * .5f;
                    for (int j = 0; j <= rows; j++)
                    {
                        float height = 1.18f + step * j;
                        Box(xx, height * .5f, z + j, .052f, height, .052f, Navy);
                    }
                    Beam(P(xx, 1.19f, z), P(xx, 1.19f + step * rows, z + rows), .09f, Navy);
                }
                for (int i = 0; i < 3; i++) Box(x, .68f + i * .18f, z - .045f, w, .18f, .07f, i == 1 ? White : Blue);
                for (int i = -1; i <= 1; i += 2) Box(x + i * w * .44f, .82f, z - .065f, .075f, .82f, .09f, Deep);
            }
            private void Plinth(float x, float z, float w, float d, float h)
            {
                Box(x, .095f, z, w + .45f, .19f, d + .38f, Deep);
                Box(x, .23f, z, w + .26f, .115f, d + .24f, Sky);
                Box(x, .295f + (h - .39f) * .5f, z, w, h - .39f, d, Navy);
                Box(x, h - .06f, z, w + .15f, .13f, d + .14f, Ivory);
                Box(x, h - .15f, z, w + .06f, .075f, d + .06f, Gold);
            }
            private void Shirt()
            {
                for (int k = -1; k <= 1; k += 2)
                {
                    Bleachers(11.35f * k, 11.22f, 9, 5, 50 + k);
                    Banner(14.96f * k, 7.95f, 16.05f, -k, 1.24f);
                    Banner(10.38f * k, 7, 16.18f, -k, .93f);
                }
                Plinth(0, 12.48f, 12.35f, 3.45f, 1.98f);
                for (int i = 0; i < 3; i++) Word(wins[i], (i - 1) * 3.89f, .53f, 10.68f, 3.05f, 1.04f, White);
                for (int k = -1; k <= 1; k += 2) Box(k * 1.94f, 1.04f, 10.69f, .075f, .88f, .105f, Gold);
                // A stand-alone shirt silhouette with a folded crew neck and ribbed cuffs.
                Group(P(0, 1.95f, 11.9f), Quaternion.Euler(27, 0, 0), () =>
                {
                    var shirt = Outline(-4.35f, 0, -4.05f, 5.56f, -4.34f, 6.54f, -5.1f, 5.3f, -7.55f, 6.72f, -5.62f, 9.54f, -1.86f, 10.69f,
                         -1.42f, 10.28f, -.85f, 10.04f, 0, 9.93f, .85f, 10.04f, 1.42f, 10.28f, 1.86f, 10.69f,
                         5.62f, 9.54f, 7.55f, 6.72f, 5.1f, 5.3f, 4.34f, 6.54f, 4.05f, 5.56f, 4.35f, 0);
                    Panel(White, Deep, 0, .68f, shirt);
                    // Three blue stripes on the back and narrow blue shoulder tape.
                    for (int j = -1; j <= 1; j++)
                    {
                        float c = j * 2.42f;
                        Box(c, 4.95f, -.025f, 1.25f, 9.88f, .065f, "60C5FC");
                    }
                    for (int k = -1; k <= 1; k += 2)
                    {
                        Panel("60C5FC", Deep, -.055f, 0, Outline(1.795f * k, 9.83f, 1.795f * k, 10.50f, 3.045f * k, 10.12f, 3.045f * k, 9.83f));
                        Panel("54BDF9", Navy, -.04f, 0, Outline(4.34f * k, 6.54f, 5.1f * k, 5.3f, 7.55f * k, 6.72f, 5.62f * k, 9.54f, 4.3f * k, 9.94f));
                        Panel(Navy, Navy, -.082f, .03f, Outline(5.1f * k, 5.3f, 7.55f * k, 6.72f, 7.24f * k, 7.17f, 4.82f * k, 5.75f));
                        Beam(P(k * 1.78f, 10.54f, -.108f), P(k * 5.58f, 9.4f, -.108f), .27f, Navy);
                        Beam(P(k * 1.89f, 10.23f, -.1f), P(k * 5.47f, 9.15f, -.1f), .095f, Gold);
                        Beam(P(k * 4.22f, .07f, -.07f), P(k * 3.94f, 5.61f, -.07f), .14f, Blue);
                    }
                    Panel(Navy, Navy, -.13f, .05f, Outline(-2.04f, 10.59f, -1.85f, 10.76f, -1.35f, 10.33f, 0, 10.12f, 1.35f, 10.33f, 1.85f, 10.76f, 2.04f, 10.59f, 1.47f, 9.89f, 0, 9.6f, -1.47f, 9.89f));
                    Box(0, .15f, -.085f, 8.60f, .14f, .05f, Deep);
                    Word("MESSI", 0, 7.05f, -.2f, 6.49f, 1.89f, Navy, .118f);
                    Word("10", -.18f, 1.12f, -.19f, 5.47f, 5.32f, Navy, .105f);
                    for (int i = -1; i <= 1; i++)
                    {
                        float y = 12.14f - .66f * Mathf.Abs(i);
                        Box(i * 3.76f, y - 1, .43f, .25f, 3.95f, .27f, Deep);
                        Star(i * 3.76f, y, 0, 1.84f);
                    }
                });
            }
        }
    }
}

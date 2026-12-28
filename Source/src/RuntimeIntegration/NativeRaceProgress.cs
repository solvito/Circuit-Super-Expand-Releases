using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using FireCore.Geometry;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class NativeRaceProgress
    {
        private static readonly ConditionalWeakTable<LinearSpline2D, RaceProgressSearch> searches =
            new ConditionalWeakTable<LinearSpline2D, RaceProgressSearch>();
        private static readonly ConditionalWeakTable<LinearSpline2D, RaceProgressSearch>.CreateValueCallback prepare = Prepare;

        internal static void Install(Harmony harmony)
        {
            if (typeof(RacerProgressManager).Module.ModuleVersionId != new Guid("4653df00-362e-424b-8431-8a37ac7cd9a4")
                || typeof(LinearSpline2D).Module.ModuleVersionId != new Guid("e3f5b13a-79c5-49fe-a3ff-1d19b318f3cb"))
                throw new InvalidOperationException("Unsupported native race-progress methods.");
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RacerProgressManager), "UpdateProgress"),
                transpiler: new HarmonyMethod(typeof(NativeRaceProgress), nameof(ReplaceProjections)));
        }

        private static IEnumerable<CodeInstruction> ReplaceProjections(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var timeOut = typeof(float).MakeByRefType();
            var positionOut = typeof(Vector2).MakeByRefType();
            var closest = AccessTools.DeclaredMethod(typeof(LinearSpline2D), "CalcClosestTimeTo",
                new[] { typeof(Vector2), timeOut, positionOut });
            var ranged = AccessTools.DeclaredMethod(typeof(LinearSpline2D), "CalcClosestTimeTo",
                new[] { typeof(float), typeof(float), typeof(Vector2), timeOut, positionOut });
            int globalCalls = 0, rangedCalls = 0;
            foreach (var instruction in code)
            {
                string replacement;
                if (instruction.Calls(closest)) { replacement = nameof(Project); globalCalls++; }
                else if (instruction.Calls(ranged)) { replacement = nameof(ProjectInRange); rangedCalls++; }
                else continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(NativeRaceProgress), replacement);
            }
            if (globalCalls != 1 || rangedCalls != 1)
                throw new InvalidOperationException("Unexpected native race-progress projection calls.");
            return code;
        }

        private static RaceProgressSearch Prepare(LinearSpline2D spline)
        {
            var search = new RaceProgressSearch(spline);
            var checkpoints = DynamicTrackData.Checkpoints;
            if (search.Supported && checkpoints != null)
                for (int i = 0; i < checkpoints.Length; i++)
                {
                    var from = checkpoints[i];
                    var to = checkpoints[(i + 1) % checkpoints.Length];
                    if (from != null && to != null) search.PrepareRange(spline, from.TimeOnProgressPath, to.TimeOnProgressPath);
                }
            return search;
        }

        private static RaceProgressSearch Search(LinearSpline2D spline)
        {
            var search = searches.GetValue(spline, prepare);
            if (search.Matches(spline)) return search;
            searches.Remove(spline);
            return searches.GetValue(spline, prepare);
        }

        private static void Project(LinearSpline2D spline, Vector2 point, out float time, out Vector2 closest)
        {
            var search = Search(spline);
            if (search.Supported && RaceProgressSearch.Finite(point)) search.Closest(point, out time, out closest);
            else spline.CalcClosestTimeTo(point, out time, out closest);
        }

        private static void ProjectInRange(LinearSpline2D spline, float begin, float end, Vector2 point,
            out float time, out Vector2 closest)
        {
            var search = Search(spline);
            if (!search.TryClosestInRange(begin, end, point, out time, out closest))
                spline.CalcClosestTimeTo(begin, end, point, out time, out closest);
        }
    }

    // A scene's progress spline is created by DynamicTrackData.Initialize. Use
    // the shipped projection arithmetic and preserve the first-segment tie break.
    internal sealed class RaceProgressSearch
    {
        private const int LeafSize = 8;
        private readonly Vector2[] positions;
        private readonly float[] times;
        private readonly Node[] nodes;
        private readonly Dictionary<(float, float), Range> ranges = new Dictionary<(float, float), Range>();

        private struct Node
        {
            internal Vector2 Min, Max;
            internal int First, Limit;

            internal float DistanceSquared(Vector2 point)
            {
                float x = point.x < Min.x ? Min.x - point.x : point.x > Max.x ? Max.x - point.x : 0f;
                float y = point.y < Min.y ? Min.y - point.y : point.y > Max.y ? Max.y - point.y : 0f;
                return x * x + y * y;
            }
        }

        private struct Range
        {
            internal int First, Limit;
            internal Vector2 BeginPosition, EndPosition;
            internal float Begin, End;
        }

        private struct Result
        {
            internal float Distance, Time;
            internal Vector2 Position;
            internal int Segment;

            internal void Consider(Vector2 point, int segment, Vector2 start, Vector2 end, float startTime, float endTime)
            {
                new Segment2D(start, end).ClosestPointAndTimeTo(point, out var position, out var fraction);
                float distance = (position - point).sqrMagnitude;
                if (distance < Distance || (distance == Distance && segment < Segment && Segment != int.MaxValue))
                {
                    Distance = distance;
                    Time = startTime + fraction * (endTime - startTime);
                    Position = position;
                    Segment = segment;
                }
            }
        }

        internal RaceProgressSearch(LinearSpline2D spline)
        {
            positions = spline.pointPositions;
            times = spline.pointTimes;
            if (positions.Length < 2 || positions.Length != times.Length || times[0] != 0f || times[times.Length - 1] != 1f)
                return;
            for (int i = 0; i < positions.Length; i++)
                if (!Finite(positions[i]) || (i > 0 && !(times[i] > times[i - 1]))) return;
            int segments = positions.Length - 1;
            nodes = new Node[4 * ((segments + LeafSize - 1) / LeafSize)];
            BuildNode(0, 1, positions.Length);
        }

        internal bool Supported => nodes != null;

        internal bool Matches(LinearSpline2D spline)
        { return ReferenceEquals(positions, spline.pointPositions) && ReferenceEquals(times, spline.pointTimes); }

        internal static bool Finite(Vector2 point)
        { return !float.IsNaN(point.x) && !float.IsInfinity(point.x) && !float.IsNaN(point.y) && !float.IsInfinity(point.y); }

        private void BuildNode(int index, int first, int limit)
        {
            var node = new Node { First = first, Limit = limit };
            if (limit - first <= LeafSize)
            {
                var min = positions[first - 1];
                var max = min;
                for (int i = first; i < limit; i++)
                {
                    min = Vector2.Min(min, positions[i]);
                    max = Vector2.Max(max, positions[i]);
                }
                // The native closest point uses a weighted sum of the endpoints.
                // Expand the bounds past its float rounding error before pruning.
                var pad = new Vector2(
                    Math.Max(Math.Abs(min.x), Math.Abs(max.x)) * 0.000001f + 0.000001f,
                    Math.Max(Math.Abs(min.y), Math.Abs(max.y)) * 0.000001f + 0.000001f);
                node.Min = min - pad;
                node.Max = max + pad;
            }
            else
            {
                int middle = first + (limit - first) / 2;
                int left = index * 2 + 1, right = left + 1;
                BuildNode(left, first, middle);
                BuildNode(right, middle, limit);
                node.Min = Vector2.Min(nodes[left].Min, nodes[right].Min);
                node.Max = Vector2.Max(nodes[left].Max, nodes[right].Max);
            }
            nodes[index] = node;
        }

        internal void Closest(Vector2 point, out float time, out Vector2 closest)
        {
            var result = new Result { Distance = float.MaxValue, Time = -1f, Segment = int.MaxValue };
            SearchNode(0, point, ref result);
            time = result.Time;
            closest = result.Position;
        }

        private void SearchNode(int index, Vector2 point, ref Result result)
        {
            var node = nodes[index];
            if (node.Limit - node.First <= LeafSize)
            {
                for (int i = node.First; i < node.Limit; i++)
                    result.Consider(point, i, positions[i - 1], positions[i], times[i - 1], times[i]);
                return;
            }
            int left = index * 2 + 1, right = left + 1;
            float leftDistance = nodes[left].DistanceSquared(point), rightDistance = nodes[right].DistanceSquared(point);
            if (leftDistance <= rightDistance)
            {
                if (leftDistance <= result.Distance) SearchNode(left, point, ref result);
                if (rightDistance <= result.Distance) SearchNode(right, point, ref result);
            }
            else
            {
                if (rightDistance <= result.Distance) SearchNode(right, point, ref result);
                if (leftDistance <= result.Distance) SearchNode(left, point, ref result);
            }
        }

        internal void PrepareRange(LinearSpline2D spline, float begin, float end)
        {
            if (!(begin >= 0f && begin <= 1f && end >= 0f && end <= 1f)) return;
            spline.EvaluateAt(begin, out var beginPosition, out _);
            spline.EvaluateAt(end, out var endPosition, out _);
            // The shipped seam adjustment considers only the tail of the spline.
            float adjustedEnd = end < begin ? end + 1f : end;
            int first = 1;
            while (first < times.Length && times[first] < begin) first++;
            int limit = first;
            while (limit < times.Length && times[limit - 1] <= adjustedEnd) limit++;
            ranges[(begin, end)] = new Range { First = first, Limit = limit, Begin = begin, End = adjustedEnd,
                BeginPosition = beginPosition, EndPosition = endPosition };
        }

        internal bool TryClosestInRange(float begin, float end, Vector2 point, out float time, out Vector2 closest)
        {
            if (!Finite(point) || !ranges.TryGetValue((begin, end), out var range))
            {
                time = -1f;
                closest = Vector2.zero;
                return false;
            }
            var result = new Result { Distance = float.MaxValue, Time = -1f, Segment = int.MaxValue };
            for (int i = range.First; i < range.Limit; i++)
            {
                float startTime = times[i - 1], endTime = times[i];
                bool clipBegin = startTime < range.Begin, clipEnd = endTime > range.End;
                result.Consider(point, i, clipBegin ? range.BeginPosition : positions[i - 1],
                    clipEnd ? range.EndPosition : positions[i], clipBegin ? range.Begin : startTime, clipEnd ? range.End : endTime);
            }
            time = result.Time;
            closest = result.Position;
            return true;
        }
    }
}

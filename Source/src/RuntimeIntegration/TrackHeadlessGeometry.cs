using System;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private GameObject PhysicsOnlyPrimitive(PrimitiveType type, string name, Vector3 position, Vector3 size, float yaw, int layer)
        {
            // Use the same Unity primitive mesh/collider as the visual path;
            // no shader lookup, Material construction or GPU texture is needed.
            var obj = GameObject.CreatePrimitive(type); obj.name = name; obj.transform.SetParent(Root.transform, false);
            obj.transform.localPosition = position; obj.transform.localScale = size;
            obj.transform.localRotation = Quaternion.Euler(0, yaw, 0); obj.layer = layer;
            var renderer = obj.GetComponent<Renderer>();
            renderer.sharedMaterial = null; renderer.enabled = false;
            return obj;
        }
    }
}

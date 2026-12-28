using CircuitSuperstars.NetworkPhysics;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivatePhysicsPose
    {
        internal static NetworkRigidbodySnapshot FromBody(uint netId, Transform transform, Rigidbody rigidbody)
        {
            return new NetworkRigidbodySnapshot {
                netId = netId, layer = transform.gameObject.layer,
                position = rigidbody.position, rotation = rigidbody.rotation,
                velocity = rigidbody.velocity, angularVelocity = rigidbody.angularVelocity
            };
        }
    }
}

using System;
using System.Collections.Generic;
using PlayFab;
using PlayFab.Internal;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // This boundary replaces the SDK transport, not the game's local file cache.
    // There is deliberately no HTTP implementation or credential storage here.
    internal sealed class PrivateServiceTransport : ITransportPlugin
    {
        private readonly Queue<Action> callbacks = new Queue<Action>();
        public bool IsInitialized { get; private set; }
        public int RejectedRequests { get; private set; }
        public void Initialize() { IsInitialized = true; }
        public void OnDestroy() { callbacks.Clear(); IsInitialized = false; }
        public int GetPendingMessages() { return callbacks.Count; }
        public void Update()
        {
            // Callbacks may enqueue retries; process them on a subsequent frame.
            int count = callbacks.Count;
            while (count-- > 0) callbacks.Dequeue()();
        }
        public void MakeApiCall(object request)
        {
            var container = request as CallRequestContainer;
            if (container == null) throw new ArgumentException("Unknown PlayFab request container.");
            RejectedRequests++;
            container.Error = new PlayFabError {
                ApiEndpoint = container.ApiEndpoint,
                Error = PlayFabErrorCode.ServiceUnavailable,
                HttpCode = 503,
                ErrorMessage = "Official online services are unavailable in the private standalone prototype."
            };
            callbacks.Enqueue(() => container.ErrorCallback?.Invoke(container.Error));
        }
        public void SimpleGetCall(string uri, Action<byte[]> success, Action<string> error)
        { Reject(error); }
        public void SimplePutCall(string uri, byte[] payload, Action<byte[]> success, Action<string> error)
        { Reject(error); }
        public void SimplePostCall(string uri, byte[] payload, Action<byte[]> success, Action<string> error)
        { Reject(error); }
        private void Reject(Action<string> error)
        {
            RejectedRequests++;
            callbacks.Enqueue(() => error?.Invoke("Remote PlayFab files are unavailable in private mode."));
        }
    }
}

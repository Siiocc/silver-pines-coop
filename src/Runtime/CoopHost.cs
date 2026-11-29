using System;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;

namespace SilverPinesCoop.Runtime
{
    /// <summary>
    /// The frame host (Vespera's IFrameLoopHost for Unity): a MonoBehaviour on BepInEx's persistent manager object
    /// whose only job is to give <see cref="CoopRuntime"/> the game's Update / OnGUI and quit. Kept tiny because every
    /// managed type an injected IL2CPP class exposes needs [HideFromIl2Cpp].
    /// </summary>
    public sealed class CoopHost : MonoBehaviour
    {
        public static CoopHost Instance;

        private CoopRuntime _runtime;
        private bool _failed;

        public CoopHost(IntPtr ptr) : base(ptr) { }

        public CoopRuntime Runtime
        {
            [HideFromIl2Cpp] get => _runtime;
        }

        public bool KeepRunning => _runtime != null && _runtime.KeepRunning;

        private void Awake()
        {
            Instance = this;
            try
            {
                _runtime = new CoopRuntime();
            }
            catch (Exception e)
            {
                _failed = true;
                Plugin.L.LogError($"Co-op runtime failed to start: {e}");
            }
        }

        private void Update()
        {
            if (_failed || _runtime == null)
                return;
            try
            {
                _runtime.Frame();
            }
            catch (Exception e)
            {
                Plugin.L.LogError(e);
            }
        }

        private void OnGUI()
        {
            try
            {
                _runtime?.OnGui();
            }
            catch (Exception e)
            {
                Plugin.L.LogError(e);
            }
        }

        // still before SteamManager.OnDestroy shuts Steam down; afterwards no Steam call is safe any more
        private void OnApplicationQuit() => _runtime?.Shutdown();

        private void OnDestroy()
        {
            _runtime?.Dispose();
            _runtime = null;
            if (Instance == this)
                Instance = null;
        }
    }
}

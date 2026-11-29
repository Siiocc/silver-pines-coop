using SilverPinesCoop.Net.Core;
using UnityEngine;

namespace SilverPinesCoop.Runtime
{
    /// <summary>The network plus the in-game services a sync module may use (Vespera's AdapterContext): on-screen
    /// notices, the shared-checkpoint lock and the other player's puppet position.</summary>
    public interface ICoopHost : ICoopNet
    {
        /// <summary>A message in the middle of the screen for a few seconds.</summary>
        void ShowNotice(string text, float seconds = 4f);

        /// <summary>A shared checkpoint save / load is in progress.</summary>
        bool SaveBusy { get; }

        /// <summary>The other player's newest reported character position and the room it was in.</summary>
        bool TryGetPeerPosition(ulong peer, out Vector3 position, out uint room);
    }
}

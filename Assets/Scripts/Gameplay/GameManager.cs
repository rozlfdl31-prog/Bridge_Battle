using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;
using System;

namespace BridgeBattle.Gameplay
{
    public class GameManager : NetworkBehaviour
    {
        [Header("Spawn Points")]
        [SerializeField] private Transform player1SpawnPoint;
        [SerializeField] private Transform player2SpawnPoint;

        [Header("Player")]
        [SerializeField] private GameObject playerPrefab;

        private readonly NetworkVariable<bool> isRoundOver = new NetworkVariable<bool>(
            false,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server);

        private readonly NetworkVariable<ulong> winnerClientId = new NetworkVariable<ulong>(
            ulong.MaxValue,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server);

        private bool playersSpawned;
        private string targetSceneName;

        public static GameManager Instance { get; private set; }
        public bool IsRoundOver => isRoundOver.Value;
        public ulong WinnerClientId => winnerClientId.Value;

        public event Action<bool, ulong> RoundStateChanged;

        private void Awake()
        {
            Instance = this;
        }

        public override void OnNetworkSpawn()
        {
            isRoundOver.OnValueChanged += HandleRoundOverChanged;
            winnerClientId.OnValueChanged += HandleWinnerChanged;

            if (!IsServer)
            {
                NotifyRoundStateChanged();
                return;
            }

            targetSceneName = gameObject.scene.name;
            isRoundOver.Value = false;
            winnerClientId.Value = ulong.MaxValue;

            if (NetworkManager.Singleton?.SceneManager != null)
            {
                NetworkManager.Singleton.SceneManager.OnLoadEventCompleted += HandleLoadEventCompleted;
            }

            Debug.Log($"[GameManager] Waiting for all clients to finish loading '{targetSceneName}'.");
        }

        public override void OnNetworkDespawn()
        {
            isRoundOver.OnValueChanged -= HandleRoundOverChanged;
            winnerClientId.OnValueChanged -= HandleWinnerChanged;

            if (NetworkManager.Singleton?.SceneManager != null)
            {
                NetworkManager.Singleton.SceneManager.OnLoadEventCompleted -= HandleLoadEventCompleted;
            }
        }

        public override void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }

            base.OnDestroy();
        }

        private void HandleLoadEventCompleted(string sceneName, LoadSceneMode loadSceneMode, List<ulong> clientsCompleted, List<ulong> clientsTimedOut)
        {
            if (!IsServer || playersSpawned)
                return;

            if (sceneName != targetSceneName)
                return;

            if (clientsTimedOut.Count > 0)
            {
                Debug.LogWarning($"[GameManager] Scene load timed out for {clientsTimedOut.Count} client(s).");
                return;
            }

            Debug.Log($"[GameManager] All clients finished loading '{sceneName}'. Spawning players now.");
            SpawnPlayersIfReady();
        }

        private void HandleRoundOverChanged(bool previousValue, bool newValue)
        {
            NotifyRoundStateChanged();
        }

        private void HandleWinnerChanged(ulong previousValue, ulong newValue)
        {
            NotifyRoundStateChanged();
        }

        private void NotifyRoundStateChanged()
        {
            RoundStateChanged?.Invoke(isRoundOver.Value, winnerClientId.Value);
        }

        private void SpawnPlayersIfReady()
        {
            if (playersSpawned)
                return;

            if (NetworkManager.Singleton == null)
                return;

            List<ulong> clientIds = new List<ulong>(NetworkManager.Singleton.ConnectedClientsIds);
            clientIds.Sort();

            if (clientIds.Count < 2)
            {
                Debug.Log("[GameManager] Not enough players connected yet.");
                return;
            }

            SpawnPlayerForClient(clientIds[0], player1SpawnPoint.position, 0);
            SpawnPlayerForClient(clientIds[1], player2SpawnPoint.position, 1);

            playersSpawned = true;
            Debug.Log("[GameManager] Both players spawned.");
        }

        public void ReportPlayerDefeated(ulong defeatedClientId)
        {
            if (!IsServer || isRoundOver.Value)
                return;

            ulong winnerId = FindWinnerClientId(defeatedClientId);
            if (winnerId == ulong.MaxValue)
            {
                Debug.LogWarning("[GameManager] Could not determine winner.");
                return;
            }

            winnerClientId.Value = winnerId;
            isRoundOver.Value = true;
            Debug.Log($"[GameManager] Round over. Winner clientId: {winnerId}, defeated clientId: {defeatedClientId}");
        }

        public void RetryRound()
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsHost)
                return;

            if (!isRoundOver.Value)
                return;

            DespawnExistingPlayers();

            playersSpawned = false;
            isRoundOver.Value = false;
            winnerClientId.Value = ulong.MaxValue;

            string sceneName = gameObject.scene.name;
            targetSceneName = sceneName;
            NetworkManager.Singleton.SceneManager.LoadScene(sceneName, LoadSceneMode.Single);
        }

        private void DespawnExistingPlayers()
        {
            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                if (!NetworkManager.Singleton.ConnectedClients.TryGetValue(clientId, out var clientData))
                    continue;

                var playerObject = clientData.PlayerObject;
                if (playerObject != null && playerObject.IsSpawned)
                {
                    playerObject.Despawn(true);
                }
            }
        }

        private ulong FindWinnerClientId(ulong defeatedClientId)
        {
            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                if (clientId != defeatedClientId)
                    return clientId;
            }

            return ulong.MaxValue;
        }

        private void SpawnPlayerForClient(ulong clientId, Vector3 spawnPosition, int playerSlot)
        {
            GameObject playerInstance = Instantiate(playerPrefab, spawnPosition, Quaternion.identity);
            NetworkObject networkObject = playerInstance.GetComponent<NetworkObject>();
            PlayerController playerController = playerInstance.GetComponent<PlayerController>();

            if (networkObject == null)
            {
                Debug.LogError("[GameManager] Player prefab is missing NetworkObject.");
                Destroy(playerInstance);
                return;
            }

            networkObject.SpawnAsPlayerObject(clientId, true);
            playerController?.SetPlayerSlot(playerSlot);
        }
    }
}

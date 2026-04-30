using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using TMPro;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Lobbies;
using Unity.Services.Lobbies.Models;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif
#if UNITY_EDITOR
using UnityEditor;
#endif
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace BridgeBattle.Networking
{
    public class RelayLobbyManager : MonoBehaviour
    {
        private const string RelayConnectionType = "dtls";
        private const string RelayJoinCodeKey = "relayJoinCode";
        private const string LobbyStateKey = "state";

        [Header("Core")]
        [SerializeField] private string gameSceneName = "Game";
        [SerializeField] private string lobbySceneName = "Lobby";
        [SerializeField, Min(2)] private int maxPlayers = 2;
        [SerializeField] private bool useUniqueAuthenticationProfile = true;

        [Header("UI")]
        [SerializeField] private Button hostButton;
        [SerializeField] private Button joinButton;
        [SerializeField] private TMP_InputField joinCodeInput;
        [SerializeField] private TextMeshProUGUI statusText;
        [SerializeField] private TextMeshProUGUI joinCodeText;

        private NetworkManager networkManager;
        private UnityTransport unityTransport;

        private Lobby currentLobby;
        private Coroutine heartbeatCoroutine;
        private bool servicesReady;
        private bool isBusy;
        private bool gameSceneLoading;
        private bool isReturningToLobby;
        private bool isQuittingApplication;
        private string authenticationProfile;

        public static RelayLobbyManager Instance { get; private set; }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);
            Application.runInBackground = true;

            networkManager = GetComponent<NetworkManager>();
            unityTransport = GetComponent<UnityTransport>();

            ValidateCoreReferences();
            TryAutoWireLobbyUi();
            RegisterUiCallbacks();
            RegisterNetworkCallbacks();
        }

        private async void Start()
        {
            if (!Application.isPlaying)
            {
                return;
            }

            SetJoinCodeLabel("-");
            SetBusy(false);
            UpdateStatus("Initializing services...");

            try
            {
                await EnsureServicesAsync();
                UpdateStatus("Ready. Create a room or join by room code.");
            }
            catch (Exception exception)
            {
                UpdateStatus($"Services init failed: {exception.Message}", true);
            }
        }

        private void OnEnable()
        {
            SceneManager.sceneLoaded += HandleSceneLoaded;
        }

        private void OnDisable()
        {
            SceneManager.sceneLoaded -= HandleSceneLoaded;
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }

            UnregisterUiCallbacks();
            UnregisterNetworkCallbacks();
            StopHeartbeat();
        }

        private void Update()
        {
            if (WasQuitPressedThisFrame())
            {
                QuitApplication();
            }
        }

        private void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (scene.name != lobbySceneName)
            {
                return;
            }

            TryAutoWireLobbyUi();
            RegisterUiCallbacks();
            SetBusy(false);
            isReturningToLobby = false;
            gameSceneLoading = false;

            if (networkManager != null && networkManager.IsListening)
            {
                UpdateStatus("Network session is still active.");
            }
            else if (servicesReady)
            {
                UpdateStatus("Ready. Create a room or join by room code.");
            }
        }

        private void ValidateCoreReferences()
        {
            if (networkManager == null)
            {
                Debug.LogError("[RelayLobbyManager] NetworkManager component is missing.");
            }

            if (unityTransport == null)
            {
                Debug.LogError("[RelayLobbyManager] UnityTransport component is missing.");
            }
        }

        private void RegisterUiCallbacks()
        {
            if (hostButton != null)
            {
                hostButton.onClick.RemoveListener(OnHostButtonPressed);
                hostButton.onClick.AddListener(OnHostButtonPressed);
            }

            if (joinButton != null)
            {
                joinButton.onClick.RemoveListener(OnJoinButtonPressed);
                joinButton.onClick.AddListener(OnJoinButtonPressed);
            }
        }

        private void UnregisterUiCallbacks()
        {
            if (hostButton != null)
            {
                hostButton.onClick.RemoveListener(OnHostButtonPressed);
            }

            if (joinButton != null)
            {
                joinButton.onClick.RemoveListener(OnJoinButtonPressed);
            }
        }

        private void RegisterNetworkCallbacks()
        {
            if (networkManager == null)
            {
                return;
            }

            networkManager.OnClientConnectedCallback -= HandleClientConnected;
            networkManager.OnClientConnectedCallback += HandleClientConnected;

            networkManager.OnClientDisconnectCallback -= HandleClientDisconnected;
            networkManager.OnClientDisconnectCallback += HandleClientDisconnected;
        }

        private void UnregisterNetworkCallbacks()
        {
            if (networkManager == null)
            {
                return;
            }

            networkManager.OnClientConnectedCallback -= HandleClientConnected;
            networkManager.OnClientDisconnectCallback -= HandleClientDisconnected;
        }

        private async void OnHostButtonPressed()
        {
            await CreateLobbyAndStartHostAsync();
        }

        private async void OnJoinButtonPressed()
        {
            await JoinLobbyAndStartClientAsync();
        }

        private async Task EnsureServicesAsync()
        {
            if (servicesReady)
            {
                return;
            }

            var initializationOptions = new InitializationOptions();
            if (useUniqueAuthenticationProfile)
            {
                authenticationProfile = BuildAuthenticationProfile();
                initializationOptions.SetProfile(authenticationProfile);
            }

            await UnityServices.InitializeAsync(initializationOptions);

            if (!AuthenticationService.Instance.IsSignedIn)
            {
                await AuthenticationService.Instance.SignInAnonymouslyAsync();
            }

            servicesReady = true;
            Debug.Log($"[RelayLobbyManager] Signed in as {AuthenticationService.Instance.PlayerId} using profile {AuthenticationService.Instance.Profile}");
        }

        private async Task CreateLobbyAndStartHostAsync()
        {
            if (!CanStartSession())
            {
                return;
            }

            SetBusy(true);

            try
            {
                await EnsureServicesAsync();
                UpdateStatus("Creating relay allocation...");

                var allocation = await RelayService.Instance.CreateAllocationAsync(maxPlayers - 1);
                var relayJoinCode = await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId);

                ConfigureHostRelay(allocation);

                UpdateStatus("Creating lobby...");
                currentLobby = await LobbyService.Instance.CreateLobbyAsync(
                    "Bridge Battle",
                    maxPlayers,
                    new CreateLobbyOptions
                    {
                        IsPrivate = true,
                        Data = new Dictionary<string, DataObject>
                        {
                            {
                                RelayJoinCodeKey,
                                new DataObject(DataObject.VisibilityOptions.Member, relayJoinCode)
                            },
                            {
                                LobbyStateKey,
                                new DataObject(DataObject.VisibilityOptions.Public, "waiting", DataObject.IndexOptions.S1)
                            }
                        },
                        Player = BuildLobbyPlayer("Host")
                    });

                SetJoinCodeLabel(currentLobby.LobbyCode);
                StartHeartbeat(currentLobby.Id);

                UpdateStatus("Starting host...");
                if (!networkManager.StartHost())
                {
                    throw new InvalidOperationException("NetworkManager.StartHost() returned false.");
                }

                UpdateStatus("Room created. Share the room code and wait for Player 2.");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                UpdateStatus($"Host start failed: {exception.Message}", true);
                await SafeDeleteLobbyAsync();
            }
            finally
            {
                SetBusy(false);
            }
        }

        private async Task JoinLobbyAndStartClientAsync()
        {
            if (!CanStartSession())
            {
                return;
            }

            var lobbyCode = joinCodeInput != null ? joinCodeInput.text.Trim().ToUpperInvariant() : string.Empty;
            if (string.IsNullOrWhiteSpace(lobbyCode))
            {
                UpdateStatus("Enter the room code first.", true);
                return;
            }

            SetBusy(true);

            try
            {
                await EnsureServicesAsync();

                UpdateStatus("Joining lobby...");
                currentLobby = await LobbyService.Instance.JoinLobbyByCodeAsync(
                    lobbyCode,
                    new JoinLobbyByCodeOptions
                    {
                        Player = BuildLobbyPlayer("Client")
                    });

                SetJoinCodeLabel(currentLobby.LobbyCode);

                if (currentLobby.Data == null ||
                    !currentLobby.Data.TryGetValue(RelayJoinCodeKey, out var relayCodeData) ||
                    string.IsNullOrWhiteSpace(relayCodeData.Value))
                {
                    throw new InvalidOperationException("Relay join code is missing from the lobby data.");
                }

                UpdateStatus("Joining relay...");
                var joinAllocation = await RelayService.Instance.JoinAllocationAsync(relayCodeData.Value);
                ConfigureClientRelay(joinAllocation);

                UpdateStatus("Starting client...");
                if (!networkManager.StartClient())
                {
                    throw new InvalidOperationException("NetworkManager.StartClient() returned false.");
                }

                UpdateStatus("Client started. Waiting for host to enter the game.");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                UpdateStatus($"Join failed: {exception.Message}", true);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void ConfigureHostRelay(Allocation allocation)
        {
            var relayEndpoint = FindRelayEndpoint(allocation.ServerEndpoints, RelayConnectionType);
            unityTransport.SetHostRelayData(
                relayEndpoint.Host,
                (ushort)relayEndpoint.Port,
                allocation.AllocationIdBytes,
                allocation.Key,
                allocation.ConnectionData,
                relayEndpoint.Secure);
        }

        private void ConfigureClientRelay(JoinAllocation allocation)
        {
            var relayEndpoint = FindRelayEndpoint(allocation.ServerEndpoints, RelayConnectionType);
            unityTransport.SetClientRelayData(
                relayEndpoint.Host,
                (ushort)relayEndpoint.Port,
                allocation.AllocationIdBytes,
                allocation.Key,
                allocation.ConnectionData,
                allocation.HostConnectionData,
                relayEndpoint.Secure);
        }

        private static RelayServerEndpoint FindRelayEndpoint(List<RelayServerEndpoint> endpoints, string connectionType)
        {
            foreach (var endpoint in endpoints)
            {
                if (endpoint.ConnectionType == connectionType)
                {
                    return endpoint;
                }
            }

            throw new InvalidOperationException($"No relay endpoint found for connection type '{connectionType}'.");
        }

        private Player BuildLobbyPlayer(string role)
        {
            var playerId = AuthenticationService.Instance.PlayerId;

            return new Player(
                id: playerId,
                data: new Dictionary<string, PlayerDataObject>
                {
                    {
                        "role",
                        new PlayerDataObject(PlayerDataObject.VisibilityOptions.Member, role)
                    }
                });
        }

        private void HandleClientConnected(ulong clientId)
        {
            if (networkManager == null)
            {
                return;
            }

            if (clientId == networkManager.LocalClientId)
            {
                UpdateStatus(networkManager.IsHost
                    ? "Host connected. Waiting for Player 2."
                    : "Connected. Waiting for host to start the match.");
            }

            if (!networkManager.IsServer || gameSceneLoading)
            {
                return;
            }

            if (networkManager.ConnectedClientsIds.Count < maxPlayers)
            {
                return;
            }

            gameSceneLoading = true;
            _ = LockLobbyAndLoadGameAsync();
        }

        private void HandleClientDisconnected(ulong clientId)
        {
            if (networkManager == null)
            {
                return;
            }

            if (isQuittingApplication)
            {
                return;
            }

            if (clientId == networkManager.LocalClientId)
            {
                UpdateStatus(GetFriendlyDisconnectMessage(), true);

                if (SceneManager.GetActiveScene().name != lobbySceneName)
                {
                    SceneManager.LoadScene(lobbySceneName, LoadSceneMode.Single);
                }
            }
            else if (networkManager.IsServer)
            {
                UpdateStatus("Player 2 disconnected. Waiting for reconnection.");
                gameSceneLoading = false;
            }
        }

        private string GetFriendlyDisconnectMessage()
        {
            if (isReturningToLobby)
            {
                return "Returned to lobby.";
            }

            string reason = networkManager.DisconnectReason;
            if (string.IsNullOrWhiteSpace(reason))
            {
                return "Disconnected from the session.";
            }

            if (reason.Contains("TransportShutdown", StringComparison.OrdinalIgnoreCase) ||
                reason.Contains("transport was shutdown", StringComparison.OrdinalIgnoreCase))
            {
                return "Match ended and the network session closed.";
            }

            return $"Disconnected: {reason}";
        }

        public async void ReturnToLobby()
        {
            await ReturnToLobbyAsync();
        }

        public void QuitApplication()
        {
            if (isQuittingApplication)
            {
                return;
            }

            isQuittingApplication = true;
            _ = QuitApplicationAsync();
        }

        private async Task ReturnToLobbyAsync()
        {
            if (isReturningToLobby)
                return;

            isReturningToLobby = true;
            SetBusy(true);
            UpdateStatus("Returning to lobby...");

            try
            {
                if (currentLobby != null && AuthenticationService.Instance.IsSignedIn)
                {
                    if (IsLobbyHost())
                    {
                        await LobbyService.Instance.DeleteLobbyAsync(currentLobby.Id);
                    }
                    else
                    {
                        await LobbyService.Instance.RemovePlayerAsync(currentLobby.Id, AuthenticationService.Instance.PlayerId);
                    }
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[RelayLobbyManager] Leave lobby cleanup failed: {exception.Message}");
            }
            finally
            {
                currentLobby = null;
                StopHeartbeat();
                gameSceneLoading = false;
                SetJoinCodeLabel("-");

                if (networkManager != null && networkManager.IsListening)
                {
                    networkManager.Shutdown();
                }

                SceneManager.LoadScene(lobbySceneName, LoadSceneMode.Single);
            }
        }

        private async Task QuitApplicationAsync()
        {
            SetBusy(true);
            UpdateStatus("Closing game...");

            try
            {
                if (currentLobby != null && AuthenticationService.Instance.IsSignedIn)
                {
                    if (IsLobbyHost())
                    {
                        await LobbyService.Instance.DeleteLobbyAsync(currentLobby.Id);
                    }
                    else
                    {
                        await LobbyService.Instance.RemovePlayerAsync(currentLobby.Id, AuthenticationService.Instance.PlayerId);
                    }
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[RelayLobbyManager] Quit cleanup failed: {exception.Message}");
            }
            finally
            {
                currentLobby = null;
                StopHeartbeat();
                gameSceneLoading = false;
                SetJoinCodeLabel("-");

                if (networkManager != null && networkManager.IsListening)
                {
                    networkManager.Shutdown();
                }

                QuitRuntime();
            }
        }

        private async Task LockLobbyAndLoadGameAsync()
        {
            try
            {
                UpdateStatus("Both players connected. Loading game...");

                if (currentLobby != null)
                {
                    currentLobby = await LobbyService.Instance.UpdateLobbyAsync(
                        currentLobby.Id,
                        new UpdateLobbyOptions
                        {
                            IsLocked = true,
                            Data = new Dictionary<string, DataObject>
                            {
                                {
                                    LobbyStateKey,
                                    new DataObject(DataObject.VisibilityOptions.Public, "starting", DataObject.IndexOptions.S1)
                                }
                            }
                        });
                }

                networkManager.SceneManager.LoadScene(gameSceneName, LoadSceneMode.Single);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                UpdateStatus($"Scene load failed: {exception.Message}", true);
                gameSceneLoading = false;
            }
        }

        private void StartHeartbeat(string lobbyId)
        {
            StopHeartbeat();
            heartbeatCoroutine = StartCoroutine(HeartbeatLoop(lobbyId));
        }

        private void StopHeartbeat()
        {
            if (heartbeatCoroutine == null)
            {
                return;
            }

            StopCoroutine(heartbeatCoroutine);
            heartbeatCoroutine = null;
        }

        private IEnumerator HeartbeatLoop(string lobbyId)
        {
            var wait = new WaitForSecondsRealtime(15f);

            while (!string.IsNullOrWhiteSpace(lobbyId))
            {
                if (currentLobby == null || !IsLobbyHost())
                {
                    heartbeatCoroutine = null;
                    yield break;
                }

                var heartbeatTask = LobbyService.Instance.SendHeartbeatPingAsync(lobbyId);
                while (!heartbeatTask.IsCompleted)
                {
                    yield return null;
                }

                if (heartbeatTask.Exception != null)
                {
                    Debug.LogException(heartbeatTask.Exception);
                }

                yield return wait;
            }

            heartbeatCoroutine = null;
        }

        private bool IsLobbyHost()
        {
            return currentLobby != null &&
                   AuthenticationService.Instance.IsSignedIn &&
                   currentLobby.HostId == AuthenticationService.Instance.PlayerId;
        }

        private bool CanStartSession()
        {
            if (networkManager == null || unityTransport == null)
            {
                UpdateStatus("NetworkManager setup is incomplete.", true);
                return false;
            }

            if (isBusy)
            {
                return false;
            }

            if (networkManager.IsListening)
            {
                UpdateStatus("A network session is already running.", true);
                return false;
            }

            return true;
        }

        private async Task SafeDeleteLobbyAsync()
        {
            try
            {
                if (currentLobby == null)
                {
                    return;
                }

                if (IsLobbyHost())
                {
                    await LobbyService.Instance.DeleteLobbyAsync(currentLobby.Id);
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[RelayLobbyManager] Lobby cleanup failed: {exception.Message}");
            }
            finally
            {
                currentLobby = null;
                StopHeartbeat();
                SetJoinCodeLabel("-");
            }
        }

        private void SetBusy(bool busy)
        {
            isBusy = busy;
            bool canUseLobbyControls = !busy && (networkManager == null || !networkManager.IsListening);

            if (hostButton != null)
            {
                hostButton.interactable = canUseLobbyControls;
            }

            if (joinButton != null)
            {
                joinButton.interactable = canUseLobbyControls;
            }

            if (joinCodeInput != null)
            {
                joinCodeInput.interactable = canUseLobbyControls;
            }
        }

        private void UpdateStatus(string message, bool isError = false)
        {
            Debug.Log($"[RelayLobbyManager] {message}");

            if (statusText == null)
            {
                return;
            }

            statusText.text = message;
            statusText.color = isError ? new Color(0.95f, 0.35f, 0.35f) : Color.white;
        }

        private void SetJoinCodeLabel(string code)
        {
            if (joinCodeText == null)
            {
                return;
            }

            joinCodeText.text = $"Room Code: {code}";
        }

        private void TryAutoWireLobbyUi()
        {
            hostButton ??= FindByName<Button>("HostButton");
            joinButton ??= FindByName<Button>("JoinButton");
            joinCodeInput ??= FindByName<TMP_InputField>("JoinCodeInput");
            statusText ??= FindByName<TextMeshProUGUI>("StatusText");
            joinCodeText ??= FindByName<TextMeshProUGUI>("JoinCodeText");
        }

        private static T FindByName<T>(string objectName) where T : Component
        {
            var target = GameObject.Find(objectName);
            return target != null ? target.GetComponent<T>() : null;
        }

        private static string BuildAuthenticationProfile()
        {
            return $"bb_{System.Diagnostics.Process.GetCurrentProcess().Id}";
        }

        private static bool WasQuitPressedThisFrame()
        {
#if ENABLE_INPUT_SYSTEM
            return Keyboard.current != null && Keyboard.current.escapeKey.wasPressedThisFrame;
#else
            return Input.GetKeyDown(KeyCode.Escape);
#endif
        }

        private static void QuitRuntime()
        {
#if UNITY_EDITOR
            EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }
    }
}

using System.Collections;
using BridgeBattle.Gameplay;
using BridgeBattle.Networking;
using TMPro;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.UI;

namespace BridgeBattle.UI
{
    public class GameUiController : MonoBehaviour
    {
        [Header("UI")]
        [SerializeField] private GameObject resultPanel;
        [SerializeField] private TextMeshProUGUI resultText;
        [SerializeField] private TextMeshProUGUI resultSubText;
        [SerializeField] private Button retryButton;
        [SerializeField] private Button exitButton;

        private GameManager boundGameManager;
        private Coroutine bindCoroutine;
        private CanvasGroup resultCanvasGroup;

        private void Awake()
        {
            TryAutoWire();
            EnsureCanvasGroup();
            RegisterButtonCallbacks();
            SetResultPanelVisible(false);
        }

        private void OnEnable()
        {
            bindCoroutine = StartCoroutine(BindWhenReady());
        }

        private void OnDisable()
        {
            if (bindCoroutine != null)
            {
                StopCoroutine(bindCoroutine);
                bindCoroutine = null;
            }

            UnbindGameManager();
        }

        private IEnumerator BindWhenReady()
        {
            while (GameManager.Instance == null || !GameManager.Instance.IsSpawned)
            {
                yield return null;
            }

            BindGameManager(GameManager.Instance);
            RefreshUi();
        }

        private void BindGameManager(GameManager gameManager)
        {
            if (boundGameManager == gameManager)
                return;

            UnbindGameManager();
            boundGameManager = gameManager;
            boundGameManager.RoundStateChanged += HandleRoundStateChanged;
        }

        private void UnbindGameManager()
        {
            if (boundGameManager == null)
                return;

            boundGameManager.RoundStateChanged -= HandleRoundStateChanged;
            boundGameManager = null;
        }

        private void HandleRoundStateChanged(bool isRoundOver, ulong winnerClientId)
        {
            RefreshUi();
        }

        private void RefreshUi()
        {
            if (boundGameManager == null)
            {
                SetResultPanelVisible(false);
                return;
            }

            bool isRoundOver = boundGameManager.IsRoundOver;
            SetResultPanelVisible(isRoundOver);

            if (!isRoundOver)
                return;

            ulong localClientId = NetworkManager.Singleton != null ? NetworkManager.Singleton.LocalClientId : ulong.MaxValue;
            bool isLocalWinner = boundGameManager.WinnerClientId == localClientId;
            bool isHost = NetworkManager.Singleton != null && NetworkManager.Singleton.IsHost;

            if (resultText != null)
            {
                resultText.text = isLocalWinner ? "You Win!" : "You Lose!";
            }

            if (resultSubText != null)
            {
                resultSubText.text = isHost
                    ? "Press Retry to restart, or Exit to return to the lobby."
                    : "Wait for the host to retry, or press Exit to leave the match.";
            }

            if (retryButton != null)
            {
                retryButton.gameObject.SetActive(isHost);
            }
        }

        private void RegisterButtonCallbacks()
        {
            if (retryButton != null)
            {
                retryButton.onClick.RemoveListener(HandleRetryPressed);
                retryButton.onClick.AddListener(HandleRetryPressed);
            }

            if (exitButton != null)
            {
                exitButton.onClick.RemoveListener(HandleExitPressed);
                exitButton.onClick.AddListener(HandleExitPressed);
            }
        }

        private void HandleRetryPressed()
        {
            boundGameManager?.RetryRound();
        }

        private void HandleExitPressed()
        {
            RelayLobbyManager.Instance?.ReturnToLobby();
        }

        private void SetResultPanelVisible(bool visible)
        {
            if (resultPanel == null)
            {
                return;
            }

            // Keep the controller alive even if it is attached directly to ResultPanel.
            if (resultCanvasGroup != null)
            {
                resultCanvasGroup.alpha = visible ? 1f : 0f;
                resultCanvasGroup.interactable = visible;
                resultCanvasGroup.blocksRaycasts = visible;
                return;
            }

            resultPanel.SetActive(visible);
        }

        private void TryAutoWire()
        {
            resultPanel ??= FindGameObject("ResultPanel");
            resultText ??= FindComponent<TextMeshProUGUI>("ResultText");
            resultSubText ??= FindComponent<TextMeshProUGUI>("ResultSubText");
            retryButton ??= FindComponent<Button>("RetryButton");
            exitButton ??= FindComponent<Button>("ExitButton");
        }

        private static GameObject FindGameObject(string objectName)
        {
            return GameObject.Find(objectName);
        }

        private static T FindComponent<T>(string objectName) where T : Component
        {
            GameObject target = GameObject.Find(objectName);
            return target != null ? target.GetComponent<T>() : null;
        }

        private void EnsureCanvasGroup()
        {
            if (resultPanel == null)
                return;

            resultCanvasGroup = resultPanel.GetComponent<CanvasGroup>();
            if (resultCanvasGroup == null)
            {
                resultCanvasGroup = resultPanel.AddComponent<CanvasGroup>();
            }
        }
    }
}

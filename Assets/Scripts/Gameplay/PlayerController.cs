using Unity.Netcode;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace BridgeBattle.Gameplay
{
    [RequireComponent(typeof(NetworkObject))]
    [RequireComponent(typeof(Rigidbody2D))]
    [RequireComponent(typeof(BoxCollider2D))]
    [RequireComponent(typeof(SpriteRenderer))]
    public class PlayerController : NetworkBehaviour
    {
        private const int LeftPlayerSlot = 0;
        private const int RightPlayerSlot = 1;

        [Header("Movement")]
        [SerializeField] private float moveStep = 0.4f;
        [SerializeField] private float pushStep = 0.6f;
        [SerializeField] private float collisionCheckDistance = 1.0f;
        [SerializeField] private float collisionTolerance = 0.05f;
        [SerializeField] private float comboChainTolerance = 0.2f;
        [SerializeField] private float pushFollowSpacing = 0.9f;
        [SerializeField] private float comboResetDelay = 1.25f;
        [SerializeField] private float comboPushBonus = 0.2f;
        [SerializeField] private int maxComboCount = 5;

        [Header("Visuals")]
        [SerializeField] private SpriteRenderer spriteRenderer;
        [SerializeField] private Sprite player1Sprite;
        [SerializeField] private Sprite player2Sprite;

        [Header("Bridge")]
        [SerializeField] private float bridgeLimitX = 4.0f;
        [SerializeField] private float fallSpeed = 3.5f;
        [SerializeField] private float defeatY = -4.0f;
        [SerializeField] private float fallExitOffsetX = 0.15f;
        [SerializeField] private float fallExitOffsetY = 0.05f;

        private Rigidbody2D rb;
        private BoxCollider2D boxCollider;
        private bool isFalling;
        private bool hasReportedDefeat;
        private float lastSuccessfulPushTime = float.NegativeInfinity;

        private readonly NetworkVariable<Vector3> syncedPosition = new NetworkVariable<Vector3>(
            default,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server);

        private readonly NetworkVariable<bool> syncedIsFalling = new NetworkVariable<bool>(
            false,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server);

        private readonly NetworkVariable<int> syncedComboCount = new NetworkVariable<int>(
            0,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server);

        private readonly NetworkVariable<int> syncedPlayerSlot = new NetworkVariable<int>(
            LeftPlayerSlot,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server);

        public int PlayerSlot => syncedPlayerSlot.Value;

        public override void OnNetworkSpawn()
        {
            rb = GetComponent<Rigidbody2D>();
            boxCollider = GetComponent<BoxCollider2D>();
            spriteRenderer ??= GetComponent<SpriteRenderer>();
            syncedPosition.OnValueChanged += HandlePositionChanged;
            syncedIsFalling.OnValueChanged += HandleFallingStateChanged;
            syncedPlayerSlot.OnValueChanged += HandlePlayerSlotChanged;

            if (IsServer)
            {
                syncedPosition.Value = transform.position;
                syncedIsFalling.Value = false;
                syncedComboCount.Value = 0;
            }

            ApplyFallingPresentation(syncedIsFalling.Value);
            ApplyVisualBySlot(syncedPlayerSlot.Value);
        }

        public override void OnNetworkDespawn()
        {
            syncedPosition.OnValueChanged -= HandlePositionChanged;
            syncedIsFalling.OnValueChanged -= HandleFallingStateChanged;
            syncedPlayerSlot.OnValueChanged -= HandlePlayerSlotChanged;
        }

        private void Update()
        {
            if (GameManager.Instance != null && GameManager.Instance.IsRoundOver)
                return;

            if (IsSpawned && !isFalling && IsOwner && IsPushPressedThisFrame())
            {
                if (IsServer)
                {
                    TryPerformPush();
                }
                else
                {
                    RequestPushServerRpc();
                }
            }

            if (IsServer)
            {
                TickServerState();
            }
        }

        private bool IsPushPressedThisFrame()
        {
#if ENABLE_INPUT_SYSTEM
            if (Keyboard.current == null)
                return false;

            return Keyboard.current.spaceKey.wasPressedThisFrame;
#else
            return Input.GetKeyDown(KeyCode.Space);
#endif
        }

        [ServerRpc]
        private void RequestPushServerRpc()
        {
            TryPerformPush();
        }

        private void TryPerformPush()
        {
            if (isFalling)
                return;

            if (NetworkManager.Singleton == null)
                return;

            if (!IsServer)
                return;

            ulong myClientId = OwnerClientId;
            ulong targetClientId = FindOtherClientId(myClientId);

            if (targetClientId == ulong.MaxValue)
                return;

            PlayerController targetPlayer = FindPlayerByClientId(targetClientId);
            if (targetPlayer == null)
                return;

            if (targetPlayer.isFalling)
                return;

            Vector3 myPos = transform.position;
            Vector3 targetPos = targetPlayer.transform.position;

            float direction = myPos.x < targetPos.x ? 1f : -1f;
            float distance = Mathf.Abs(targetPos.x - myPos.x);

            float allowedDistance = collisionCheckDistance + collisionTolerance;
            bool comboWindowActive = IsComboWindowActive();
            if (comboWindowActive)
            {
                allowedDistance += comboChainTolerance;
            }

            if (distance <= allowedDistance)
            {
                int nextComboCount = GetNextComboCount();
                float currentPushStrength = GetPushStrength(nextComboCount);
                RegisterSuccessfulPush(nextComboCount);

                Vector3 pushedPosition = targetPos + new Vector3(direction * currentPushStrength, 0f, 0f);
                targetPlayer.ApplyPosition(pushedPosition);

                Vector3 followPosition = pushedPosition - new Vector3(direction * pushFollowSpacing, 0f, 0f);
                ApplyPosition(followPosition);
            }
            else
            {
                Vector3 movedPosition = myPos + new Vector3(direction * moveStep, 0f, 0f);
                ApplyPosition(movedPosition);
            }
        }

        private ulong FindOtherClientId(ulong myClientId)
        {
            foreach (ulong clientId in NetworkManager.Singleton.ConnectedClientsIds)
            {
                if (clientId != myClientId)
                    return clientId;
            }

            return ulong.MaxValue;
        }

        private PlayerController FindPlayerByClientId(ulong clientId)
        {
            if (!NetworkManager.Singleton.ConnectedClients.TryGetValue(clientId, out var clientData))
                return null;

            if (clientData.PlayerObject == null)
                return null;

            return clientData.PlayerObject.GetComponent<PlayerController>();
        }

        private void TickServerState()
        {
            if (!isFalling && syncedComboCount.Value > 0 && Time.time - lastSuccessfulPushTime > comboResetDelay)
            {
                ResetCombo();
            }

            if (!isFalling && Mathf.Abs(transform.position.x) > bridgeLimitX)
            {
                BeginFall();
            }

            if (!isFalling)
                return;

            Vector3 nextPosition = transform.position + Vector3.down * (fallSpeed * Time.deltaTime);
            ApplyPosition(nextPosition);

            if (!hasReportedDefeat && transform.position.y <= defeatY)
            {
                hasReportedDefeat = true;
                GameManager.Instance?.ReportPlayerDefeated(OwnerClientId);
                enabled = false;
            }
        }

        private void BeginFall()
        {
            ResetCombo();
            isFalling = true;
            syncedIsFalling.Value = true;

            float escapeDirection = Mathf.Sign(transform.position.x);
            if (Mathf.Approximately(escapeDirection, 0f))
            {
                escapeDirection = 1f;
            }

            Vector3 fallStartPosition = transform.position + new Vector3(escapeDirection * fallExitOffsetX, -fallExitOffsetY, 0f);
            ApplyFallingPresentation(true);
            ApplyPosition(fallStartPosition);
        }

        private int GetNextComboCount()
        {
            if (!IsComboWindowActive())
            {
                return 1;
            }

            return Mathf.Min(syncedComboCount.Value + 1, maxComboCount);
        }

        private bool IsComboWindowActive()
        {
            return syncedComboCount.Value > 0 && Time.time - lastSuccessfulPushTime <= comboResetDelay;
        }

        private float GetPushStrength(int comboCount)
        {
            return pushStep + comboPushBonus * Mathf.Max(0, comboCount - 1);
        }

        private void RegisterSuccessfulPush(int comboCount)
        {
            syncedComboCount.Value = comboCount;
            lastSuccessfulPushTime = Time.time;
        }

        private void ResetCombo()
        {
            syncedComboCount.Value = 0;
            lastSuccessfulPushTime = float.NegativeInfinity;
        }

        private void ApplyFallingPresentation(bool falling)
        {
            isFalling = falling;

            if (boxCollider != null)
            {
                boxCollider.enabled = !falling;
            }

            if (rb != null)
            {
                rb.linearVelocity = Vector2.zero;
                rb.simulated = !falling;
            }
        }

        private void ApplyPosition(Vector3 newPosition)
        {
            if (!isFalling)
            {
                newPosition.x = Mathf.Clamp(newPosition.x, -bridgeLimitX - 1.5f, bridgeLimitX + 1.5f);
                newPosition.y = transform.position.y;
            }

            newPosition.z = 0f;

            transform.position = newPosition;
            syncedPosition.Value = newPosition;

            if (rb != null)
            {
                rb.linearVelocity = Vector2.zero;
            }
        }

        private void HandlePositionChanged(Vector3 oldPosition, Vector3 newPosition)
        {
            if (IsServer)
                return;

            transform.position = newPosition;
        }

        private void HandleFallingStateChanged(bool oldValue, bool newValue)
        {
            if (oldValue == newValue)
                return;

            ApplyFallingPresentation(newValue);
        }

        private void HandlePlayerSlotChanged(int oldValue, int newValue)
        {
            ApplyVisualBySlot(newValue);
        }

        private void ApplyVisualBySlot(int slotIndex)
        {
            if (spriteRenderer == null)
                return;

            Sprite spriteToApply = slotIndex == LeftPlayerSlot ? player1Sprite : player2Sprite;
            if (spriteToApply != null)
            {
                spriteRenderer.sprite = spriteToApply;
            }
        }

        public void SetPlayerSlot(int slotIndex)
        {
            if (!IsServer)
                return;

            syncedPlayerSlot.Value = slotIndex;
            ApplyVisualBySlot(slotIndex);
        }
    }
}

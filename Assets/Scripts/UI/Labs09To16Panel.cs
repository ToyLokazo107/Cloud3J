using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TMPro;
using Unity.Services.CloudCode;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Cloud2026.Services;

namespace Cloud2026.UI
{
    /// <summary>Runtime wiring and diagnostics for the Labs 09–16 evidence scenes.</summary>
    public sealed class Labs09To16Panel : MonoBehaviour
    {
        [SerializeField] private UGSAuthService auth;
        [SerializeField] private Labs09To16Client labs;
        [SerializeField] private ReproductorCombate combat;
        [SerializeField] private Lab13AnalyticsConsent consent;
        [SerializeField] private TextMeshProUGUI output;

        private readonly List<string> team = new() { "HEROE_GUERRERO" };
        private readonly List<RivalPublicoCliente> rivalesDisponibles = new();
        private string rivalPlayerId;
        private bool busy;

        public IReadOnlyList<RivalPublicoCliente> RivalesDisponibles => rivalesDisponibles;
        public string RivalSeleccionado => rivalPlayerId;

        private void Awake()
        {
            EnsureUiInfrastructure();
            SetRaycastTargets();
            BindButtons();
        }

        public void Login() => Run("Iniciar sesión anónima", async () =>
        {
            Require(auth != null, "Falta UGSAuthService en esta escena.");
            var success = await auth.SignInAnonymouslyAsync();
            if (!success || !auth.IsSignedIn) throw new InvalidOperationException("No se pudo iniciar sesión. Revisa Console y Services > Authentication.");
            Show("Sesión lista. PlayerId: " + auth.PlayerId);
        });

        public void PublishDefense() => Run("Publicar defensa", async () =>
        {
            RequireSession();
            await labs.PublicarDefensaAsync("Defensa Lab09", 1, 0, team);
            Show("Defensa y nivel publicados en Cloud Save Public.");
        });

        public void SearchRivals() => Run("Buscar rivales", async () =>
        {
            RequireSession();
            var rivals = await labs.BuscarRivalesAsync();
            rivals.Rivales ??= new List<RivalPublicoCliente>();
            rivalesDisponibles.Clear();
            rivalesDisponibles.AddRange(rivals.Rivales);
            rivalPlayerId = rivalesDisponibles.Count > 0 ? rivalesDisponibles[0].PlayerId : null;
            var selected = rivalesDisponibles.Count == 0 ? null : rivalesDisponibles[0];
            Show($"BuscarRival: {rivals.Mensaje}\nEstado={rivals.Estado} · queries={rivals.Queries} · lecturas={rivals.LecturasConsumidas}\nSeleccionado: {rivalPlayerId ?? "sin rival"} ({selected?.Tipo ?? "ninguno"})\n" + JsonUtility.ToJson(rivals, true));
        });

        public void FightPvp() => Run("Combatir rival PvP", async () =>
        {
            RequireSession();
            Require(!string.IsNullOrWhiteSpace(rivalPlayerId), "Busca rivales antes de iniciar el combate PvP.");
            var result = await combat.PelearAsync(team, rivalPlayerId);
            var selected = rivalesDisponibles.Find(rival => rival.PlayerId == rivalPlayerId);
            var battleKind = selected?.Tipo == "npc_demo" ? "NPC demo autoritativo" : "jugador PvP autoritativo";
            Show("Combate contra " + battleKind + " " + rivalPlayerId + ", victoria=" + result.Victoria + "\n" + JsonUtility.ToJson(result, true));
        });

        public void Fight() => Run("Pelear contra Bandidos", async () =>
        {
            RequireSession();
            var result = await combat.PelearAsync(team, "bandidos");
            var oldLevel = result.ProgresoAnterior?.Heroes?.Find(h => h.Id == "HEROE_GUERRERO")?.Nivel ?? 1;
            var newLevel = result.Progreso?.Heroes?.Find(h => h.Id == "HEROE_GUERRERO")?.Nivel ?? oldLevel;
            Show("Combate: victoria=" + result.Victoria + " ORO=" + result.SaldoResultante + " XP=" + result.RecompensaExperiencia +
                 " nivel Guerrero=" + oldLevel + " → " + newLevel + "\n" + JsonUtility.ToJson(result, true));
        });

        public void Repeat() => Run("Repetir combate", async () =>
        {
            RequireSession();
            var result = await combat.RepetirAsync();
            Show("Repetición determinista\n" + JsonUtility.ToJson(result, true));
        });

        public void Ranking() => Run("Actualizar y consultar ranking", async () =>
        {
            RequireSession();
            var sync = await labs.SincronizarTrofeosAsync();
            if (sync == null || !sync.Exito)
            {
                Show(sync?.Mensaje ?? "Cloud Code no devolvió el resultado de sincronización.");
                return;
            }
            var page = await labs.ConsultarRankingAsync();
            if (page == null || !page.Exito)
            {
                Show(page?.Mensaje ?? "Cloud Code no devolvió el resultado del ranking.");
                return;
            }
            Show($"Ranking '{page.LeaderboardId}' actualizado · score propio={sync.Score}\n{page.Mensaje}\n{page.DatosJson}");
        });

        public void LiveOps() => Run("Leer Remote Config / LiveOps", async () =>
        {
            RequireSession();
            var status = await labs.LeerLiveOpsAsync();
            Show("Remote Config base + override:\n" + status);
        });

        public void GrantConsent()
        {
            Run("Aceptar consentimiento Analytics", () =>
            {
                Require(consent != null, "Falta Lab13AnalyticsConsent en esta escena.");
                consent.GrantConsent();
                Show("Consentimiento de Analytics concedido explícitamente.");
                return Task.CompletedTask;
            });
        }

        public void RevokeConsent()
        {
            Run("Revocar consentimiento Analytics", () =>
            {
                Require(consent != null, "Falta Lab13AnalyticsConsent en esta escena.");
                consent.RevokeConsent();
                Show("Consentimiento revocado; Analytics queda desactivado.");
                return Task.CompletedTask;
            });
        }

        public void EmitSampleEvents()
        {
            Run("Emitir nueve eventos Analytics", () =>
            {
                Require(consent != null, "Falta Lab13AnalyticsConsent en esta escena.");
                foreach (var eventName in new[] { "battle_started", "battle_completed", "pvp_defense_published", "rival_search", "purchase_completed", "liveops_offer_viewed", "liveops_event_started", "leaderboard_viewed", "protected_write_rejected" })
                    consent.RecordTypedEvent(eventName, "lab", "Lab13", "count", 1);
                Show("Se solicitaron los nueve eventos. La emisión requiere consentimiento explícito.");
                return Task.CompletedTask;
            });
        }

        public void ReceiptDedup()
        {
            Run("Deduplicar recibo", () =>
            {
                Require(labs != null && consent != null, "Faltan los servicios de Lab13 en esta escena.");
                var first = labs.TryRecordReceipt("LAB13-RECIBO-DEMO-001");
                var second = labs.TryRecordReceipt("LAB13-RECIBO-DEMO-001");
                if (first) consent.RecordTypedEvent("purchase_completed", "lab", "Lab13", "count", 1);
                Show($"Recibo: primer registro={first}, duplicado aceptado={second}. Evento de compra emitido una vez.");
                return Task.CompletedTask;
            });
        }

        public void ProtectedAuditBeforeInitialization() => Run("Auditar Protected antes de inicializar", async () =>
        {
            Require(labs != null, "Falta Labs09To16Client en esta escena.");
            var accepted = await labs.TryWriteProtectedAsync("audit_before_init");
            Show("Antes de inicializar UGS: " + (accepted ? "la escritura de clase predeterminada se aceptó" : "fallo controlado esperado"));
        });

        public void ProtectedAuditAfterLogin() => Run("Auditar Protected tras iniciar sesión", async () =>
        {
            RequireSession();
            var accepted = await labs.TryWriteProtectedAsync("audit_after_login");
            Show("Tras iniciar sesión, escritura de clase predeterminada: " + (accepted ? "aceptada" : "rechazada"));
        });

        private void BindButtons()
        {
            var callbacks = new Dictionary<string, Action>(StringComparer.Ordinal)
            {
                ["Login"] = Login, ["Publish"] = PublishDefense, ["Search"] = SearchRivals,
                ["Pvp"] = FightPvp, ["Fight"] = Fight, ["Repeat"] = Repeat,
                ["Ranking"] = Ranking, ["LiveOps"] = LiveOps, ["Consent"] = GrantConsent,
                ["Events"] = EmitSampleEvents, ["Receipt"] = ReceiptDedup,
                ["Revoke"] = RevokeConsent, ["AuditBefore"] = ProtectedAuditBeforeInitialization,
                ["AuditAfter"] = ProtectedAuditAfterLogin
            };

            var bound = 0;
            foreach (var button in FindObjectsByType<Button>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (button.gameObject.scene != gameObject.scene || !callbacks.TryGetValue(button.name, out var callback)) continue;
                button.onClick.RemoveAllListeners();
                button.onClick.AddListener(() =>
                {
                    Debug.Log($"[Labs09-16][Click] {button.name}", button);
                    callback.Invoke();
                });
                bound++;
            }
            Debug.Log($"[Labs09-16] {bound} botones enlazados en {gameObject.scene.name}.", this);
        }

        private void EnsureUiInfrastructure()
        {
            EventSystem eventSystem = null;
            foreach (var candidate in FindObjectsByType<EventSystem>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (candidate.gameObject.scene == gameObject.scene)
                {
                    eventSystem = candidate;
                    break;
                }
            }
            if (eventSystem == null)
            {
                var go = new GameObject("EventSystem", typeof(EventSystem), typeof(UnityEngine.InputSystem.UI.InputSystemUIInputModule));
                eventSystem = go.GetComponent<EventSystem>();
                Debug.LogWarning("[Labs09-16] La escena no tenía EventSystem; se creó al iniciar Play Mode.", go);
            }
            eventSystem.gameObject.SetActive(true);
            eventSystem.enabled = true;
            var inputModule = eventSystem.GetComponent<BaseInputModule>();
            if (inputModule == null)
                inputModule = eventSystem.gameObject.AddComponent<UnityEngine.InputSystem.UI.InputSystemUIInputModule>();
            inputModule.enabled = true;
            if (inputModule is UnityEngine.InputSystem.UI.InputSystemUIInputModule inputSystemModule &&
                inputSystemModule.actionsAsset == null)
            {
                inputSystemModule.AssignDefaultActions();
                Debug.LogWarning("[Labs09-16] El módulo UI no tenía acciones Input System; se asignaron las acciones predeterminadas.", eventSystem);
            }

            foreach (var canvas in FindObjectsByType<Canvas>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (canvas.gameObject.scene != gameObject.scene) continue;
                canvas.gameObject.SetActive(true);
                canvas.enabled = true;
                var raycaster = canvas.GetComponent<GraphicRaycaster>() ?? canvas.gameObject.AddComponent<GraphicRaycaster>();
                raycaster.enabled = true;
            }
        }

        private void SetRaycastTargets()
        {
            foreach (var graphic in FindObjectsByType<Graphic>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (graphic.gameObject.scene != gameObject.scene) continue;
                var button = graphic.GetComponentInParent<Button>();
                graphic.raycastTarget = button != null && button.targetGraphic == graphic;
            }
        }

        private void RequireSession()
        {
            Require(auth != null && auth.IsSignedIn, "Inicia sesión con el botón correspondiente antes de llamar a UGS.");
            Require(labs != null, "Falta Labs09To16Client en esta escena.");
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private async void Run(string actionName, Func<Task> action)
        {
            Debug.Log($"[Labs09-16][Run] {actionName} iniciado.", this);
            if (busy)
            {
                Debug.LogWarning($"[Labs09-16] Se ignoró '{actionName}': otra acción sigue en curso.", this);
                return;
            }
            busy = true;
            try
            {
                await action();
                Debug.Log($"[Labs09-16][Run] {actionName} finalizado.", this);
            }
            catch (Exception exception)
            {
                Show($"{actionName}: {exception.Message}");
                Debug.LogException(exception, this);
            }
            finally
            {
                busy = false;
            }
        }

        private void Show(string message)
        {
            if (output != null) output.text = message;
            Debug.Log("[Labs09-16] " + message, this);
        }
    }
}

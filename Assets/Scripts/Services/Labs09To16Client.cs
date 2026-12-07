using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.Services.CloudCode;
using Unity.Services.CloudSave;
using Unity.Services.CloudSave.Models;
using Unity.Services.CloudSave.Models.Data.Player;
using Unity.Services.RemoteConfig;
using UnityEngine;

namespace Cloud2026.Services
{
    [Serializable]
    public sealed class DefensaPublicaCliente
    {
        [JsonProperty("nombre")] public string Nombre = "Defensa";
        [JsonProperty("nivelCuenta")] public int NivelCuenta = 1;
        [JsonProperty("trofeos")] public int Trofeos;
        [JsonProperty("equipo")] public List<string> Equipo = new() { "HEROE_GUERRERO" };
        [JsonProperty("actualizadaUtc")] public string ActualizadaUtc = DateTime.UtcNow.ToString("o");
    }

    public sealed class Labs09To16Client : MonoBehaviour
    {
        public const string DefaultLeaderboardId = "trofeos";
        public const string ReceiptSetKey = "labs13.analytics.receipts";
        [SerializeField] private string leaderboardId = DefaultLeaderboardId;
        public string LeaderboardId => string.IsNullOrWhiteSpace(leaderboardId) ? DefaultLeaderboardId : leaderboardId.Trim();

        public async Task PublicarDefensaAsync(string displayName, int nivel, int trofeos, List<string> equipo)
        {
            var defense = new DefensaPublicaCliente
            {
                Nombre = displayName,
                NivelCuenta = Mathf.Max(1, nivel),
                Trofeos = trofeos,
                Equipo = equipo ?? new List<string>(),
                ActualizadaUtc = DateTime.UtcNow.ToString("o")
            };

            var payload = new Dictionary<string, SaveItem>
            {
                ["defensa"] = new SaveItem(JsonConvert.SerializeObject(defense), null),
                ["nivel"] = new SaveItem(defense.NivelCuenta, null)
            };

            await CloudSaveService.Instance.Data.Player.SaveAsync(
                payload,
                new Unity.Services.CloudSave.Models.Data.Player.SaveOptions(new PublicWriteAccessClassOptions())
            );
        }

        public async Task<ResultadoBusquedaRivalesCliente> BuscarRivalesAsync()
        {
            Debug.Log("[Lab09] Llamando Tienda.BuscarRival con parámetros vacíos; el endpoint no requiere argumentos.");
            try
            {
                var resultado = await CloudCodeService.Instance.CallModuleEndpointAsync<ResultadoBusquedaRivalesCliente>(
                    "Tienda",
                    "BuscarRival",
                    new Dictionary<string, object>()
                );
                resultado ??= ResultadoBusquedaRivalesCliente.Vacio("respuesta_vacia", "Cloud Code devolvió una respuesta vacía.");
                resultado.Rivales ??= new List<RivalPublicoCliente>();
                Debug.Log($"[Lab09] BuscarRival devolvió estado={resultado.Estado}, rivales={resultado.Rivales.Count}, queries={resultado.Queries}, lecturas={resultado.LecturasConsumidas}. Mensaje: {resultado.Mensaje}");
                return resultado;
            }
            catch (CloudCodeException ex) when (IsEmptyOrBadRequest422(ex))
            {
                Debug.LogWarning($"[Lab09] Cloud Code rechazó BuscarRival con 422. Se muestra una lista vacía; verifica versión desplegada y contrato del endpoint. {ex.Message}");
                return ResultadoBusquedaRivalesCliente.Vacio("endpoint_422",
                    "BuscarRival respondió 422. Vuelve a desplegar Tienda y confirma que el endpoint acepta parámetros vacíos.");
            }
        }

        private static bool IsEmptyOrBadRequest422(CloudCodeException exception)
        {
            var details = exception.Reason + " " + exception.Message;
            return details.Contains("422", StringComparison.OrdinalIgnoreCase) ||
                   details.Contains("Unprocessable Entity", StringComparison.OrdinalIgnoreCase) ||
                   details.Contains("Bad Request", StringComparison.OrdinalIgnoreCase);
        }

        public Task<ResultadoLeaderboardCliente> SincronizarTrofeosAsync() =>
            CloudCodeService.Instance.CallModuleEndpointAsync<ResultadoLeaderboardCliente>("Tienda", "SincronizarTrofeos",
                new Dictionary<string, object> { ["leaderboardId"] = LeaderboardId });

        public async Task<string> LeerLiveOpsAsync()
        {
            var config = await RemoteConfigService.Instance.FetchConfigsAsync(
                new AtributosUsuario(),
                new AtributosApp { canal = "beta" }
            );

            return "catalogo_economia=" + config.GetJson("catalogo_economia", "{}") +
                   "\nliveops_overrides=" + config.GetJson("liveops_overrides", "{\"activo\":false}");
        }

        public Task<ResultadoLeaderboardCliente> ConsultarRankingAsync() =>
            CloudCodeService.Instance.CallModuleEndpointAsync<ResultadoLeaderboardCliente>("Tienda", "ConsultarTrofeos",
                new Dictionary<string, object> { ["leaderboardId"] = LeaderboardId });

        public bool TryRecordReceipt(string receiptId)
        {
            if (string.IsNullOrWhiteSpace(receiptId)) return false;

            var values = new HashSet<string>(
                PlayerPrefs.GetString(ReceiptSetKey, "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries),
                StringComparer.Ordinal
            );

            if (!values.Add(receiptId)) return false;

            PlayerPrefs.SetString(ReceiptSetKey, string.Join("\n", values));
            PlayerPrefs.Save();
            return true;
        }

        public async Task<bool> TryWriteProtectedAsync(string key = "audit_client_write")
        {
            try
            {
                await CloudSaveService.Instance.Data.Player.SaveAsync(
                    new Dictionary<string, SaveItem>
                    {
                        [key] = new SaveItem(DateTime.UtcNow.ToString("O"), null)
                    },
                    new Unity.Services.CloudSave.Models.Data.Player.SaveOptions()
                );
                return true;
            }
            catch (Exception ex)
            {
                Debug.Log("[Lab16] Escritura Protected directa rechazada: " + ex.Message);
                return false;
            }
        }
    }

    [Serializable]
    public sealed class ResultadoLeaderboardCliente
    {
        [JsonProperty("exito")] public bool Exito;
        [JsonProperty("leaderboardId")] public string LeaderboardId = "";
        [JsonProperty("score")] public int? Score;
        [JsonProperty("mensaje")] public string Mensaje = "";
        [JsonProperty("datosJson")] public string DatosJson = "";
    }

    [Serializable]
    public sealed class ResultadoBusquedaRivalesCliente
    {
        [JsonProperty("rivales")] public List<RivalPublicoCliente> Rivales = new();
        [JsonProperty("queries")] public int Queries;
        [JsonProperty("lecturasConsumidas")] public int LecturasConsumidas;
        [JsonProperty("estado")] public string Estado = "ok";
        [JsonProperty("mensaje")] public string Mensaje = "";

        public static ResultadoBusquedaRivalesCliente Vacio(string estado, string mensaje) =>
            new() { Estado = estado, Mensaje = mensaje, Rivales = new List<RivalPublicoCliente>() };
    }

    [Serializable]
    public sealed class RivalPublicoCliente
    {
        [JsonProperty("playerId")] public string PlayerId = "";
        [JsonProperty("nivel")] public int Nivel;
        [JsonProperty("tipo")] public string Tipo = "jugador";
        [JsonProperty("defensa")] public DefensaPublicaCliente Defensa = new();
    }
}


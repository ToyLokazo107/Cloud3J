using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Services.CloudCode.Core;
using Unity.Services.CloudCode.Apis;
using Unity.Services.CloudCode.Shared;
using Unity.Services.CloudSave.Model;
using Unity.Services.Leaderboards.Model;

namespace Tienda;

public sealed partial class TiendaModule
{
    [CloudCodeFunction("BuscarRival")]
    public async Task<ResultadoBusquedaRivales> BuscarRival(IExecutionContext context, string? filtro = null)
    {
        if (string.IsNullOrWhiteSpace(context.PlayerId))
        {
            _logger.LogWarning("BuscarRival no recibió PlayerId; se devuelve una lista vacía.");
            return ResultadoBusquedaRivales.Vacio("sesion_requerida", "Inicia sesión para buscar rivales.");
        }

        var own = await _api.CloudSaveData.GetPublicItemsAsync(context, context.ServiceToken, context.ProjectId,
            context.PlayerId, new List<string> { "nivel", "defensa" });
        var ownItems = own?.Data?.Results ?? new List<Item>();
        var ownLevel = ownItems.FirstOrDefault(i => i.Key == "nivel");
        // Un filtro de nivel público propio es opcional. Para jugadores nuevos o perfiles
        // todavía no publicados se busca usando nivel 1 y la respuesta puede ser vacía.
        var level = ownLevel == null ? 1 : ToInt(ownLevel.Value, 1);
        var found = new Dictionary<string, RivalPublico>(StringComparer.Ordinal);
        var queries = 0;
        var reads = ownItems.Count;
        foreach (var delta in new[] { 2, 4, 6, 8, 10 })
        {
            var query = new QueryIndexBody(new List<FieldFilter>
            {
                new("nivel", Math.Max(1, level - delta), FieldFilter.OpEnum.GE),
                new("nivel", level + delta, FieldFilter.OpEnum.LE)
            }, new List<string> { "nivel", "defensa" }, 0, 20, 0);
            queries++;
            ApiResponse<QueryIndexResponse> result;
            try
            {
                result = await _api.CloudSaveData.QueryPublicPlayerDataAsync(context, context.ServiceToken,
                    context.ProjectId, query);
            }
            catch (ApiException ex) when (ex.Response?.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotFound)
            {
                _logger.LogWarning(ex,
                    "BuscarRival: consulta del índice public_level_index/nivel rechazada ({StatusCode}). Configure el índice Public Player Data en development.",
                    ex.Response?.StatusCode);
                return ResultadoBusquedaRivales.Vacio("indice_no_configurado",
                    "No se pudo consultar el índice público 'nivel'. Créalo en Cloud Save > Indexes para el entorno development.",
                    queries, reads);
            }

            var pageRows = result?.Data?.Results ?? new List<QueryIndexResponseResultsInner>();
            reads += pageRows.Count;
            foreach (var item in pageRows)
            {
                var playerId = item.Id?.ActualInstance?.ToString();
                if (string.IsNullOrWhiteSpace(playerId) || playerId == context.PlayerId || found.ContainsKey(playerId)) continue;
                var items = item.Data ?? new List<Item>();
                var token = items.FirstOrDefault(i => i.Key == "defensa")?.Value;
                if (token == null) continue;
                try
                {
                    found[playerId] = new RivalPublico { PlayerId = playerId,
                        Nivel = ToInt(items.FirstOrDefault(i => i.Key == "nivel")?.Value, 1),
                        Defensa = ParseDefense(token) };
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "BuscarRival: se omitió una defensa pública inválida de {PlayerId}.", playerId);
                }
            }
            if (found.Count >= 2) break;
        }
        var rivals = found.Values.Take(5).ToList();
        var estado = "ok";
        var message = $"Se encontraron {rivals.Count} rivales públicos.";
        if (rivals.Count == 0)
        {
            var demo = CreateDemoRival();
            rivals.Add(new RivalPublico
            {
                PlayerId = demo.Id,
                Nivel = 1,
                Tipo = "npc_demo",
                Defensa = new DefensaPublica
                {
                    Nombre = demo.Nombre,
                    NivelCuenta = 1,
                    Trofeos = 0,
                    Equipo = demo.Equipo?.Select(hero => hero.Id).ToList() ?? new List<string>(),
                    ActualizadaUtc = DateTime.UtcNow.ToString("o")
                }
            });
            estado = "demo_npc";
            message = "No hay otros jugadores públicos para este nivel; se seleccionó un rival NPC de demostración.";
        }
        _logger.LogInformation("BuscarRival: PlayerId={PlayerId}, nivel={Level}, queries={Queries}, lecturas={Reads}, rivales={Rivals}.",
            context.PlayerId, level, queries, reads, rivals.Count);
        return new ResultadoBusquedaRivales
        {
            Rivales = rivals, Queries = queries, LecturasConsumidas = reads,
            Estado = estado, Mensaje = message
        };
    }

    [CloudCodeFunction("SincronizarTrofeos")]
    public async Task<ResultadoLeaderboard> SincronizarTrofeos(IExecutionContext context, string? leaderboardId = null)
    {
        if (string.IsNullOrWhiteSpace(context.PlayerId))
            return ResultadoLeaderboard.Error(NormalizeLeaderboardId(leaderboardId), "Inicia sesión antes de sincronizar trofeos.");
        var id = NormalizeLeaderboardId(leaderboardId);
        var progress = await ReadProtected<ProgresoJugador>(context, "progreso") ?? new ProgresoJugador();
        try
        {
            await _api.Leaderboards.AddLeaderboardPlayerScoreAsync(context, context.ServiceToken,
                Guid.Parse(context.ProjectId), id, context.PlayerId!, new AddLeaderboardScore(progress.Trofeos));
            return ResultadoLeaderboard.Ok(id, progress.Trofeos, "Trofeos sincronizados desde progreso protegido.");
        }
        catch (ApiException ex) when (IsLeaderboardMissing(ex))
        {
            _logger.LogWarning(ex, "No existe el leaderboard {LeaderboardId}; crea ese ID en el Dashboard.", id);
            return ResultadoLeaderboard.Error(id, $"No existe el leaderboard '{id}'. Créalo en Unity Dashboard > Leaderboards (Integer, orden descendente) o configura el ID correcto en Labs09To16Client.");
        }
    }

    [CloudCodeFunction("ConsultarTrofeos")]
    public async Task<ResultadoLeaderboard> ConsultarTrofeos(IExecutionContext context, string? leaderboardId = null)
    {
        var id = NormalizeLeaderboardId(leaderboardId);
        try
        {
            var page = await _api.Leaderboards.GetLeaderboardScoresAsync(context, context.AccessToken,
                Guid.Parse(context.ProjectId), id, false, 0, 25);
            return ResultadoLeaderboard.Ok(id, null, "Ranking consultado.", JsonConvert.SerializeObject(page.Data));
        }
        catch (ApiException ex) when (IsLeaderboardMissing(ex))
        {
            _logger.LogWarning(ex, "No existe el leaderboard {LeaderboardId}; no se pudo consultar.", id);
            return ResultadoLeaderboard.Error(id, $"No existe el leaderboard '{id}'. Créalo en Unity Dashboard > Leaderboards (Integer, orden descendente) o configura el ID correcto en Labs09To16Client.");
        }
    }

    private static string NormalizeLeaderboardId(string? leaderboardId) =>
        string.IsNullOrWhiteSpace(leaderboardId) ? DefaultLeaderboardId : leaderboardId.Trim();

    private static bool IsLeaderboardMissing(ApiException exception) =>
        exception.Response?.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity;

    private static int ToInt(object? value, int fallback)
    {
        if (value == null) return fallback;
        try { return Convert.ToInt32(value); } catch { }
        try { return JToken.FromObject(value).Value<int>(); } catch { return fallback; }
    }

    private static DefensaPublica ParseDefense(object value)
    {
        var token = value as JToken ?? JToken.FromObject(value);
        if (token.Type == JTokenType.String) token = JToken.Parse(token.Value<string>() ?? "{}");
        return token.ToObject<DefensaPublica>() ?? new DefensaPublica();
    }
}

public sealed class ResultadoLeaderboard
{
    [JsonProperty("exito")] public bool Exito { get; set; }
    [JsonProperty("leaderboardId")] public string LeaderboardId { get; set; } = "";
    [JsonProperty("score")] public int? Score { get; set; }
    [JsonProperty("mensaje")] public string Mensaje { get; set; } = "";
    [JsonProperty("datosJson")] public string DatosJson { get; set; } = "";

    public static ResultadoLeaderboard Ok(string id, int? score, string mensaje, string datos = "") =>
        new() { Exito = true, LeaderboardId = id, Score = score, Mensaje = mensaje, DatosJson = datos };

    public static ResultadoLeaderboard Error(string id, string mensaje) =>
        new() { Exito = false, LeaderboardId = id, Mensaje = mensaje };
}

public sealed class RivalPublico
{
    [JsonProperty("playerId")] public string PlayerId { get; set; } = "";
    [JsonProperty("nivel")] public int Nivel { get; set; }
    [JsonProperty("tipo")] public string Tipo { get; set; } = "jugador";
    [JsonProperty("defensa")] public DefensaPublica Defensa { get; set; } = new();
}
public sealed class DefensaPublica
{
    [JsonProperty("nombre")] public string Nombre { get; set; } = "";
    [JsonProperty("nivelCuenta")] public int NivelCuenta { get; set; } = 1;
    [JsonProperty("trofeos")] public int Trofeos { get; set; }
    [JsonProperty("equipo")] public List<string> Equipo { get; set; } = new();
    [JsonProperty("actualizadaUtc")] public string ActualizadaUtc { get; set; } = "";
}


public sealed partial class TiendaModule
{
    private static CatalogoEconomia? ApplyLiveOps(CatalogoEconomia? baseCatalog, LiveOpsOverrides? overrides)
    {
        if (baseCatalog == null || overrides?.Activo != true) return baseCatalog;
        var merged = Newtonsoft.Json.JsonConvert.DeserializeObject<CatalogoEconomia>(
            Newtonsoft.Json.JsonConvert.SerializeObject(baseCatalog)) ?? new CatalogoEconomia();
        foreach (var item in overrides.Ofertas ?? new())
        {
            var offer = merged.Compras?.FirstOrDefault(x => x.Id == item.Id);
            if (offer != null && item.CuestaCantidad is > 0) offer.CuestaCantidad = item.CuestaCantidad.Value;
        }
        return merged;
    }

    private static void ApplyLootOverrides(TablaRivales? baseTable, LiveOpsOverrides? overrides)
    {
        if (baseTable?.Rivales == null || overrides?.Activo != true) return;
        foreach (var item in overrides.Loot ?? new())
        {
            var rival = baseTable.Rivales.FirstOrDefault(x => x.Id == item.Id);
            if (rival == null) continue;
            if (item.RecompensaOro is >= 0) rival.RecompensaOro = item.RecompensaOro.Value;
            if (item.RecompensaTrofeos is >= 0) rival.RecompensaTrofeos = item.RecompensaTrofeos.Value;
        }
    }
}


public sealed class ResultadoBusquedaRivales
{
    [JsonProperty("rivales")] public List<RivalPublico> Rivales { get; set; } = new();
    [JsonProperty("queries")] public int Queries { get; set; }
    [JsonProperty("lecturasConsumidas")] public int LecturasConsumidas { get; set; }
    [JsonProperty("estado")] public string Estado { get; set; } = "ok";
    [JsonProperty("mensaje")] public string Mensaje { get; set; } = "";

    public static ResultadoBusquedaRivales Vacio(string estado, string mensaje, int queries = 0, int lecturas = 0) =>
        new() { Estado = estado, Mensaje = mensaje, Queries = queries, LecturasConsumidas = lecturas };
}



using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Services.CloudCode.Apis;
using Unity.Services.CloudCode.Core;
using Unity.Services.CloudCode.Shared;
using Unity.Services.CloudSave.Model;

namespace Tienda;

/// <summary>Endpoints autoritativos de economía y combate para el módulo Tienda.</summary>
public sealed partial class TiendaModule
{
    private const string BalancesKey = "saldos";
    private const string InventoryKey = "inventario";
    private const string OperationsKey = "operaciones";
    private const string ProgressKey = "progreso";
    private const string LastFightKey = "ultimo_combate";
    private const string DemoRivalId = "demo_publico";
    private const string DefaultLeaderboardId = "trofeos";
    private const int MaxOperations = 20;
    private readonly IGameApiClient _api;
    private readonly ILogger<TiendaModule> _logger;

    public TiendaModule(IGameApiClient api, ILogger<TiendaModule> logger)
    {
        _api = api;
        _logger = logger;
    }

    [CloudCodeFunction("HoraDelServidor")]
    public object HoraDelServidor(IExecutionContext context) => new
    {
        horaUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        entorno = context.EnvironmentId,
        playerId = context.PlayerId
    };

    /// <summary>
    /// El cliente solo puede elegir una oferta del catálogo e identificar su intento.
    /// Precio, saldo, jugador y premio se obtienen en el servidor.
    /// </summary>
    [CloudCodeFunction("ComprarHeroe")]
    public async Task<ResultadoCompra> ComprarHeroe(
        IExecutionContext context, string idCompra, string idOperacion)
    {
        RequirePlayer(context);
        RequireOperationId(idOperacion);

        var state = await LoadPlayerState(context);
        var prior = state.Operations.Find(o => o.Id == idOperacion);
        if (prior != null)
        {
            prior.Result.Repetida = true;
            return prior.Result;
        }

        var catalog = await LoadRemoteConfig<CatalogoEconomia>(context, "catalogo_economia");
        catalog = ApplyLiveOps(catalog, await LoadRemoteConfig<LiveOpsOverrides>(context, "liveops_overrides"));
        var offer = catalog?.Compras?.FirstOrDefault(c => c.Id == idCompra);
        if (offer == null)
            return ResultadoCompra.Rechazo(idOperacion, "La compra no existe en el catálogo.");
        if (offer.CuestaCantidad <= 0 || string.IsNullOrWhiteSpace(offer.CuestaMoneda) ||
            string.IsNullOrWhiteSpace(offer.EntregaItem))
            return ResultadoCompra.Rechazo(idOperacion, "La oferta del catálogo no es válida.");

        var balance = state.Balances.Monedas.FirstOrDefault(m => m.Id == offer.CuestaMoneda);
        var current = balance?.Cantidad ?? 0;
        if (current < offer.CuestaCantidad)
            return ResultadoCompra.Rechazo(idOperacion,
                $"Fondos insuficientes: tienes {current} {offer.CuestaMoneda} y cuesta {offer.CuestaCantidad}.");

        balance!.Cantidad -= offer.CuestaCantidad;
        var isHero = offer.EntregaItem.StartsWith("HEROE_", StringComparison.OrdinalIgnoreCase);
        if (!isHero)
            return ResultadoCompra.Rechazo(idOperacion, "ComprarHeroe solo acepta héroes incluidos en el catálogo.");
        var inventoryList = state.Inventory.Heroes;
        if (inventoryList.Contains(offer.EntregaItem, StringComparer.Ordinal))
            return ResultadoCompra.Rechazo(idOperacion, "El jugador ya posee este elemento.");
        for (var i = 0; i < Math.Max(1, offer.EntregaCantidad); i++)
            inventoryList.Add(offer.EntregaItem);

        var result = new ResultadoCompra
        {
            Aceptada = true,
            Repetida = false,
            IdOperacion = idOperacion,
            Mensaje = "Compra realizada.",
            SaldoResultante = balance.Cantidad,
            IdItem = offer.EntregaItem
        };
        state.Operations.Add(new OperacionCompra { Id = idOperacion, Result = result.Clone() });
        if (state.Operations.Count > MaxOperations)
            state.Operations.RemoveRange(0, state.Operations.Count - MaxOperations);

        try
        {
            await SaveProtectedBatch(context, new[]
            {
                ProtectedItem(BalancesKey, state.Balances, state.WriteLocks),
                ProtectedItem(InventoryKey, state.Inventory, state.WriteLocks),
                ProtectedItem(OperationsKey, state.Operations, state.WriteLocks)
            });
            _logger.LogInformation("Compra {Compra} aplicada al jugador {PlayerId}", idCompra, context.PlayerId);
            return result;
        }
        catch (ApiException ex) when (StatusOf(ex) == HttpStatusCode.Conflict)
        {
            return ResultadoCompra.Rechazo(idOperacion, "El estado cambió en paralelo. Reintenta con el mismo idOperacion.");
        }
    }

    [CloudCodeFunction("ResolverCombate")]
    public async Task<ResultadoCombate> ResolverCombate(
        IExecutionContext context, List<string> equipo, string idRival)
    {
        RequirePlayer(context);
        if (equipo == null || equipo.Count is < 1 or > 3)
            throw new Exception("El equipo debe contener entre uno y tres héroes.");
        if (equipo.Any(string.IsNullOrWhiteSpace) || equipo.Distinct(StringComparer.Ordinal).Count() != equipo.Count)
            throw new Exception("El equipo contiene identificadores vacíos o repetidos.");

        var state = await LoadPlayerState(context);
        foreach (var heroId in equipo)
            if (!state.Inventory.Heroes.Contains(heroId, StringComparer.Ordinal))
                throw new Exception($"El jugador no posee el héroe {heroId}.");

        var config = await LoadRemoteConfigs(context, "tabla_heroes", "rivales_npc");
        var heroTable = FromRemoteConfig<TablaHeroes>(config["tabla_heroes"], "tabla_heroes");
        var npcTable = FromRemoteConfig<TablaRivales>(config["rivales_npc"], "rivales_npc");
        var liveOps = await LoadRemoteConfig<LiveOpsOverrides>(context, "liveops_overrides");
        ApplyLootOverrides(npcTable, liveOps);
        var npc = idRival == DemoRivalId
            ? CreateDemoRival()
            : npcTable?.Rivales?.FirstOrDefault(n => n.Id == idRival);
        var ownTeam = equipo.Select(id => CreateHero(id, heroTable)).ToList();
        List<BattleHero> enemyTeam;
        var pvpReward = npcTable?.Rivales?.FirstOrDefault(n => n.Id == "pvp");
        if (npc != null)
        {
            if (npc.Equipo == null || npc.Equipo.Count == 0) throw new Exception("El rival NPC no tiene equipo.");
            enemyTeam = npc.Equipo.Select(CreateNpcHero).ToList();
        }
        else
        {
            if (idRival == context.PlayerId) throw new Exception("No puedes combatir contra tu propia defensa.");
            var publicItems = await _api.CloudSaveData.GetPublicItemsAsync(context, context.ServiceToken,
                context.ProjectId, idRival, new List<string> { "defensa" });
            var token = publicItems.Data.Results?.FirstOrDefault(x => x.Key == "defensa")?.Value;
            var defense = token == null ? null : ParseDefense(token);
            if (defense?.Equipo == null || defense.Equipo.Count is < 1 or > 3)
                throw new Exception("El rival no tiene defensa pública válida.");
            var protectedItems = await _api.CloudSaveData.GetProtectedItemsAsync(context, context.ServiceToken,
                context.ProjectId, idRival, new List<string> { InventoryKey });
            var rivalInventory = FromValue<InventarioJugador>(protectedItems.Data.Results?.FirstOrDefault(x => x.Key == InventoryKey)?.Value);
            if (defense.Equipo.Any(h => rivalInventory?.Heroes.Contains(h, StringComparer.Ordinal) != true))
                throw new Exception("La defensa contiene héroes no poseídos por el rival.");
            enemyTeam = defense.Equipo.Select(h => CreateHero(h, heroTable)).ToList();
        }
        var seed = Random.Shared.Next(1, int.MaxValue);
        var fight = SimuladorCombate.Simular(ownTeam, enemyTeam, seed);
        var reward = fight.Victoria ? (npc == null ? pvpReward?.RecompensaOro ?? 200 : npc.RecompensaOro) : 0;
        var trophyReward = npc == null ? pvpReward?.RecompensaTrofeos ?? 10 : npc.RecompensaTrofeos;
        var progress = state.Progress ?? new ProgresoJugador();
        var priorProgress = JsonConvert.DeserializeObject<ProgresoJugador>(JsonConvert.SerializeObject(progress)) ?? new ProgresoJugador();
        if (fight.Victoria)
        {
            AddCurrency(state.Balances, "ORO", reward);
            progress.Ganados++;
            progress.Trofeos += trophyReward;
            progress.ExperienciaTotal += Math.Max(1, trophyReward * 5);
            progress.NivelCuenta = Math.Max(1, 1 + progress.ExperienciaTotal / 100);
            progress.ExperienciaSiguienteNivel = progress.ExperienciaTotal % 100;
            foreach (var heroId in equipo)
            {
                var hero = progress.Heroes.FirstOrDefault(h => h.Id == heroId);
                if (hero == null) { hero = new ProgresoHeroe { Id = heroId, Nivel = 1 }; progress.Heroes.Add(hero); }
                hero.Experiencia += Math.Max(1, trophyReward * 5);
                while (hero.Experiencia >= hero.Nivel * 100) { hero.Experiencia -= hero.Nivel * 100; hero.Nivel++; }
            }
        }
        else
        {
            progress.Perdidos++;
            progress.Trofeos = Math.Max(0, progress.Trofeos - (npc == null ? 5 : npc.RecompensaTrofeos / 2));
        }

        var result = new ResultadoCombate
        {
            Semilla = seed,
            IdRival = idRival,
            EquipoPropio = ownTeam,
            EquipoRival = enemyTeam,
            Victoria = fight.Victoria,
            Turnos = fight.Turnos,
            BattleLog = fight.BattleLog,
            RecompensaOro = reward,
            RecompensaExperiencia = fight.Victoria ? Math.Max(1, trophyReward * 5) : 0,
            Progreso = progress,
            ProgresoAnterior = priorProgress,
            SaldoResultante = CurrencyAmount(state.Balances, "ORO"),
            InventarioHeroes = state.Inventory.Heroes.ToList(),
            Repeticion = false,
            FechaUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
        };
        var snapshot = new CombateGuardado
        {
            Semilla = seed,
            IdRival = idRival,
            EquipoPropio = ownTeam,
            EquipoRival = enemyTeam,
            Resultado = result.Clone()
        };
        try
        {
            await SaveProtectedBatch(context, new[]
            {
                ProtectedItem(BalancesKey, state.Balances, state.WriteLocks),
                ProtectedItem(ProgressKey, progress, state.WriteLocks),
                ProtectedItem(LastFightKey, snapshot, state.WriteLocks)
            });
            _logger.LogInformation("Combate {Rival} resuelto para {PlayerId}; victoria={Victoria}", idRival, context.PlayerId, fight.Victoria);
            try
            {
                await _api.Leaderboards.AddLeaderboardPlayerScoreAsync(context, context.ServiceToken, Guid.Parse(context.ProjectId), DefaultLeaderboardId, context.PlayerId!, new Unity.Services.Leaderboards.Model.AddLeaderboardScore(progress.Trofeos));
            }
            catch (Exception leaderboardError)
            {
                _logger.LogWarning(leaderboardError, "El combate se guardó, pero no se sincronizó el leaderboard. Reintenta SincronizarTrofeos.");
            }
            return result;
        }
        catch (ApiException ex) when (StatusOf(ex) == HttpStatusCode.Conflict)
        {
            throw new Exception("El estado cambió durante el combate. Vuelve a consultar antes de iniciar otro.");
        }
    }

    [CloudCodeFunction("RepetirCombate")]
    public async Task<ResultadoCombate> RepetirCombate(IExecutionContext context)
    {
        RequirePlayer(context);
        var saved = await ReadProtected<CombateGuardado>(context, LastFightKey);
        if (saved?.Resultado == null || saved.EquipoPropio == null || saved.EquipoRival == null)
            throw new Exception("Todavía no hay un combate para repetir.");
        var replay = SimuladorCombate.Simular(saved.EquipoPropio, saved.EquipoRival, saved.Semilla);
        var result = saved.Resultado.Clone();
        result.BattleLog = replay.BattleLog;
        result.Turnos = replay.Turnos;
        result.Victoria = replay.Victoria;
        result.RecompensaOro = 0;
        var currentState = await LoadPlayerState(context);
        result.SaldoResultante = CurrencyAmount(currentState.Balances, "ORO");
        result.InventarioHeroes = currentState.Inventory.Heroes.ToList();
        result.Repeticion = true;
        return result;
    }

    private async Task<PlayerState> LoadPlayerState(IExecutionContext context)
    {
        var response = await _api.CloudSaveData.GetProtectedItemsAsync(
            context, context.ServiceToken, context.ProjectId, context.PlayerId!,
            new List<string> { BalancesKey, InventoryKey, OperationsKey, ProgressKey, LastFightKey });
        var state = new PlayerState();
        foreach (var item in response.Data.Results ?? new List<Item>())
        {
            state.WriteLocks[item.Key] = item.WriteLock;
            switch (item.Key)
            {
                case BalancesKey: state.Balances = FromValue<SaldosJugador>(item.Value) ?? new SaldosJugador(); state.HasBalances = true; break;
                case InventoryKey: state.Inventory = FromValue<InventarioJugador>(item.Value) ?? new InventarioJugador(); state.HasInventory = true; break;
                case OperationsKey: state.Operations = FromValue<List<OperacionCompra>>(item.Value) ?? new List<OperacionCompra>(); break;
                case ProgressKey: state.Progress = FromValue<ProgresoJugador>(item.Value); break;
            }
        }

        if (!state.HasBalances || !state.HasInventory)
        {
            var defaults = await _api.CloudSaveData.GetItemsAsync(
                context, context.AccessToken, context.ProjectId, context.PlayerId!,
                new List<string> { BalancesKey, InventoryKey });
            if (defaults.Data.Results != null)
            {
                foreach (var item in defaults.Data.Results)
                {
                    if (item.Key == BalancesKey && !state.HasBalances)
                    {
                        state.Balances = FromValue<SaldosJugador>(item.Value) ?? new SaldosJugador();
                        state.HasBalances = true;
                    }
                    if (item.Key == InventoryKey && !state.HasInventory)
                    {
                        state.Inventory = FromValue<InventarioJugador>(item.Value) ?? new InventarioJugador();
                        state.HasInventory = true;
                    }
                }
            }
        }
        if (!state.HasBalances) state.Balances = await InitialBalances(context);
        if (!state.HasInventory) state.Inventory = new InventarioJugador();
        state.Balances.Monedas ??= new List<MonedaSaldo>();
        state.Inventory.Heroes ??= new List<string>();
        state.Inventory.Objetos ??= new List<string>();
        state.Operations ??= new List<OperacionCompra>();
        return state;
    }

    private async Task<SaldosJugador> InitialBalances(IExecutionContext context)
    {
        var catalog = await LoadRemoteConfig<CatalogoEconomia>(context, "catalogo_economia");
        var balances = new SaldosJugador
        {
            Monedas = catalog?.Monedas?.Select(m => new MonedaSaldo { Id = m.Id, Cantidad = m.Inicial }).ToList()
                       ?? new List<MonedaSaldo>()
        };
        var warriorOffer = catalog?.Compras?.FirstOrDefault(c => c.Id == "COMPRA_GUERRERO");
        var currencyId = string.IsNullOrWhiteSpace(warriorOffer?.CuestaMoneda) ? "ORO" : warriorOffer.CuestaMoneda;
        var requiredAmount = warriorOffer?.CuestaCantidad > 0 ? warriorOffer.CuestaCantidad : 500;
        var startingCurrency = balances.Monedas.FirstOrDefault(m => m.Id == currencyId);
        if (startingCurrency == null)
        {
            balances.Monedas.Add(new MonedaSaldo { Id = currencyId, Cantidad = requiredAmount });
        }
        else
        {
            // A first-time player must be able to buy the configured starter hero.
            startingCurrency.Cantidad = Math.Max(startingCurrency.Cantidad, requiredAmount);
        }
        return balances;
    }

    private async Task<T?> LoadRemoteConfig<T>(IExecutionContext context, string key) where T : class
    {
        var values = await LoadRemoteConfigs(context, key);
        return values.TryGetValue(key, out var token) ? FromRemoteConfig<T>(token, key) : null;
    }

    private async Task<Dictionary<string, JToken?>> LoadRemoteConfigs(IExecutionContext context, params string[] keys)
    {
        var response = await _api.RemoteConfigSettings.AssignSettingsGetAsync(
            context, context.AccessToken, context.ProjectId, context.EnvironmentId, null!, keys.ToList());
        var settings = response.Data?.Configs?.Settings;
        return keys.ToDictionary(k => k, k => settings != null && settings.TryGetValue(k, out var value)
            ? value is JToken token ? token : JToken.FromObject(value)
            : null);
    }

    private async Task<T?> ReadProtected<T>(IExecutionContext context, string key) where T : class
    {
        var result = await _api.CloudSaveData.GetProtectedItemsAsync(
            context, context.ServiceToken, context.ProjectId, context.PlayerId!, new List<string> { key });
        var item = result.Data.Results?.FirstOrDefault(i => i.Key == key);
        return item?.Value == null ? null : FromValue<T>(item.Value);
    }

    private async Task SaveProtectedBatch(IExecutionContext context, IEnumerable<SetItemBody> items)
    {
        var body = new SetItemBatchBody(items.ToList());
        await _api.CloudSaveData.SetProtectedItemBatchAsync(
            context, context.ServiceToken, context.ProjectId, context.PlayerId!, body);
    }

    private static SetItemBody ProtectedItem<T>(string key, T value, Dictionary<string, string?> locks) =>
        // Cloud Save values can be either JSON objects or arrays (for example, operaciones).
        // JObject.FromObject throws when given a collection; JToken preserves either shape.
        new(key, JToken.FromObject(value!), locks.TryGetValue(key, out var writeLock) ? writeLock! : null!);

    private static T? FromValue<T>(object? value) where T : class
    {
        if (value == null) return null;
        var token = value as JToken ?? JToken.FromObject(value);
        if (token.Type == JTokenType.String && token.Value<string>() is string json &&
            (json.TrimStart().StartsWith("{") || json.TrimStart().StartsWith("[")))
            token = JToken.Parse(json);

        token = NormalizeCloudSaveToken(token, typeof(T));
        return token.ToObject<T>();
    }

    /// <summary>Remote Config values can arrive as objects or as arrays of keyed records.</summary>
    private static T? FromRemoteConfig<T>(JToken? token, string key) where T : class
    {
        if (token == null || token.Type == JTokenType.Null) return null;
        if (token.Type == JTokenType.String && token.Value<string>() is string json &&
            (json.TrimStart().StartsWith("{") || json.TrimStart().StartsWith("[")))
            token = JToken.Parse(json);

        if (token is JObject envelope && envelope.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out var nested))
            token = nested;
        else if (token is JObject keyedEnvelope &&
                 string.Equals(ReadRecordId(keyedEnvelope), key, StringComparison.OrdinalIgnoreCase))
            token = keyedEnvelope.Property("value", StringComparison.OrdinalIgnoreCase)?.Value ??
                    keyedEnvelope.Property("valor", StringComparison.OrdinalIgnoreCase)?.Value ?? token;

        var type = typeof(T);
        if (type == typeof(TablaHeroes))
            token = NormalizeNamedCollection(token, "heroes");
        else if (type == typeof(TablaRivales))
            token = NormalizeNamedCollection(token, "rivales");
        else if (type == typeof(CatalogoEconomia))
            token = NormalizeCatalog(token);

        return token.ToObject<T>();
    }

    private static JToken NormalizeCloudSaveToken(JToken token, Type targetType)
    {
        if (targetType == typeof(SaldosJugador))
            return NormalizeBalances(token);
        if (targetType == typeof(InventarioJugador))
            return NormalizeInventory(token);
        if (targetType == typeof(ProgresoJugador))
        {
            if (token is JArray progress) return KeyedRecordsToObject(progress);
            if (token is JObject progressMap && progressMap.Properties().All(p => p.Value is not JObject))
                return progressMap;
        }
        return token;
    }

    private static JToken NormalizeBalances(JToken token)
    {
        var normalized = NormalizeNamedCollection(token, "monedas");
        if (normalized is not JObject obj || obj["monedas"] is not JArray currencies) return normalized;
        foreach (var entry in currencies.OfType<JObject>())
        {
            if (entry.Property("cantidad", StringComparison.OrdinalIgnoreCase) != null) continue;
            var amount = entry.Property("valor", StringComparison.OrdinalIgnoreCase)?.Value ??
                         entry.Property("value", StringComparison.OrdinalIgnoreCase)?.Value;
            if (amount != null) entry["cantidad"] = amount.DeepClone();
        }
        return normalized;
    }

    private static JObject KeyedRecordsToObject(JArray records)
    {
        var result = new JObject();
        foreach (var row in records.OfType<JObject>())
        {
            var key = ReadRecordId(row);
            if (string.IsNullOrEmpty(key)) continue;
            var value = row.Property("value", StringComparison.OrdinalIgnoreCase)?.Value ??
                        row.Property("valor", StringComparison.OrdinalIgnoreCase)?.Value ??
                        row.Property("cantidad", StringComparison.OrdinalIgnoreCase)?.Value;
            if (value != null) result[key] = value.DeepClone();
        }
        return result;
    }

    /// <summary>
    /// Converts an array or an id/clave keyed dictionary into the standard
    /// { "collectionName": [ { "id": "...", ... } ] } DTO shape.
    /// </summary>
    private static JToken NormalizeNamedCollection(JToken token, string collectionName)
    {
        if (token is JArray array)
        {
            var section = FindSectionArray(array, collectionName);
            if (section != null) return new JObject { [collectionName] = IndexRecords(section) };
            return new JObject { [collectionName] = IndexRecords(array) };
        }

        if (token is not JObject obj) return token;
        if (string.Equals(ReadRecordId(obj), collectionName, StringComparison.OrdinalIgnoreCase))
        {
            var payload = obj.Property("value", StringComparison.OrdinalIgnoreCase)?.Value ??
                          obj.Property("valor", StringComparison.OrdinalIgnoreCase)?.Value;
            if (payload is JArray wrappedArray)
                return new JObject { [collectionName] = IndexRecords(wrappedArray) };
        }
        if (obj.TryGetValue(collectionName, StringComparison.OrdinalIgnoreCase, out var collection))
        {
            if (collection is JArray list)
                obj[collectionName] = IndexRecords(list);
            else if (collection is JObject map)
                obj[collectionName] = RecordsFromMap(map);
            return obj;
        }

        // The complete value itself may be a dictionary indexed by hero/rival id.
        if (obj.Properties().Any(p => p.Value is JObject || p.Value is JArray))
            return new JObject { [collectionName] = RecordsFromMap(obj) };
        return obj;
    }

    private static JToken NormalizeInventory(JToken token)
    {
        if (token is JArray array)
            return new JObject { ["heroes"] = InventoryIds(array), ["objetos"] = new JArray() };
        if (token is not JObject obj) return token;
        foreach (var name in new[] { "heroes", "objetos" })
        {
            if (!obj.TryGetValue(name, StringComparison.OrdinalIgnoreCase, out var value)) continue;
            if (value is JObject map) obj[name] = InventoryIds(map);
            else if (value is JArray list) obj[name] = InventoryIds(list);
        }
        return obj;
    }

    private static JToken NormalizeCatalog(JToken token)
    {
        if (token is JArray array)
            return CatalogFromRecords(array);
        if (token is not JObject obj) return token;

        var hasCatalogCollections = new[] { "monedas", "items", "compras" }
            .Any(name => obj.TryGetValue(name, StringComparison.OrdinalIgnoreCase, out _));
        if (!hasCatalogCollections && obj.Properties().Any(p => p.Value is JObject || p.Value is JArray))
            return CatalogFromRecords(RecordsFromMap(obj) as JArray ?? new JArray());

        foreach (var name in new[] { "monedas", "items", "compras" })
        {
            if (!obj.TryGetValue(name, StringComparison.OrdinalIgnoreCase, out var value)) continue;
            if (value is JObject map) obj[name] = RecordsFromMap(map);
            else if (value is JArray list) obj[name] = IndexRecords(list);
        }
        return obj;
    }

    private static JObject CatalogFromRecords(JArray records)
    {
        var currencies = new JArray();
        var items = new JArray();
        var purchases = new JArray();
        foreach (var record in IndexRecords(records))
        {
            if (record is not JObject obj) continue;
            var recordId = ReadRecordId(obj);
            var sectionValue = obj.Property("value", StringComparison.OrdinalIgnoreCase)?.Value ??
                               obj.Property("valor", StringComparison.OrdinalIgnoreCase)?.Value;
            if (sectionValue is JArray sectionArray && recordId != null)
            {
                var sectionName = recordId.ToLowerInvariant();
                var destination = sectionName switch
                {
                    "monedas" => currencies,
                    "items" => items,
                    "compras" => purchases,
                    _ => null
                };
                if (destination != null)
                {
                    foreach (var entry in IndexRecords(sectionArray)) destination.Add(entry);
                    continue;
                }
            }
            if (obj.Property("cuestaMoneda", StringComparison.OrdinalIgnoreCase) != null) purchases.Add(obj);
            else if (obj.Property("inicial", StringComparison.OrdinalIgnoreCase) != null ||
                     obj.Property("tipo", StringComparison.OrdinalIgnoreCase) != null) currencies.Add(obj);
            else items.Add(obj);
        }
        return new JObject { ["monedas"] = currencies, ["items"] = items, ["compras"] = purchases };
    }

    private static JArray? FindSectionArray(JArray records, string sectionName)
    {
        foreach (var record in records.OfType<JObject>())
        {
            if (!string.Equals(ReadRecordId(record), sectionName, StringComparison.OrdinalIgnoreCase)) continue;
            var payload = record.Property("value", StringComparison.OrdinalIgnoreCase)?.Value ??
                          record.Property("valor", StringComparison.OrdinalIgnoreCase)?.Value;
            if (payload is JArray array) return array;
        }
        return null;
    }

    private static JArray RecordsFromMap(JObject map, bool useKeyAsValue = false)
    {
        var records = new JArray();
        foreach (var property in map.Properties())
        {
            if (property.Value is JObject record)
            {
                var clone = UnwrapRecord(record);
                EnsureRecordId(clone, property.Name);
                records.Add(clone);
            }
            else if (useKeyAsValue)
                records.Add(property.Value.DeepClone());
            else
                records.Add(new JObject { ["id"] = property.Name, ["value"] = property.Value.DeepClone() });
        }
        return records;
    }

    private static JArray IndexRecords(JArray array)
    {
        var records = new JArray();
        foreach (var value in array)
        {
            if (value is JObject record)
            {
                var clone = UnwrapRecord(record);
                EnsureRecordId(clone, null);
                records.Add(clone);
            }
            else records.Add(value.DeepClone());
        }
        return records;
    }

    private static JArray InventoryIds(JToken values)
    {
        var ids = new JArray();
        if (values is JObject map)
        {
            foreach (var property in map.Properties())
            {
                if (property.Value is JObject record)
                {
                    var id = ReadRecordId(record) ?? property.Name;
                    ids.Add(id);
                }
                else if (property.Value.Type == JTokenType.String)
                    ids.Add(property.Value.DeepClone());
                else if (property.Value.Type == JTokenType.Boolean && property.Value.Value<bool>())
                    ids.Add(property.Name);
                else if (property.Value.Type == JTokenType.Integer && property.Value.Value<long>() > 0)
                    ids.Add(property.Name);
            }
            return ids;
        }

        if (values is not JArray array) return ids;
        foreach (var value in array)
        {
            if (value.Type == JTokenType.String) ids.Add(value.DeepClone());
            else if (value is JObject record && ReadRecordId(record) is string id) ids.Add(id);
        }
        return ids;
    }

    private static JObject UnwrapRecord(JObject record)
    {
        var payload = record.Property("value", StringComparison.OrdinalIgnoreCase)?.Value ??
                      record.Property("valor", StringComparison.OrdinalIgnoreCase)?.Value;
        if (payload is not JObject nested) return (JObject)record.DeepClone();
        var clone = (JObject)nested.DeepClone();
        EnsureRecordId(clone, ReadRecordId(record));
        return clone;
    }

    private static string? ReadRecordId(JObject record)
    {
        var id = record.Property("id", StringComparison.OrdinalIgnoreCase)?.Value ??
                 record.Property("clave", StringComparison.OrdinalIgnoreCase)?.Value ??
                 record.Property("key", StringComparison.OrdinalIgnoreCase)?.Value;
        return id?.Type == JTokenType.String ? id.Value<string>() : null;
    }

    private static void EnsureRecordId(JObject record, string? fallback)
    {
        if (record.Property("id", StringComparison.OrdinalIgnoreCase) != null) return;
        var alias = record.Property("clave", StringComparison.OrdinalIgnoreCase) ??
                    record.Property("key", StringComparison.OrdinalIgnoreCase);
        if (alias != null)
        {
            record["id"] = alias.Value.DeepClone();
            return;
        }
        if (!string.IsNullOrEmpty(fallback)) record["id"] = fallback;
    }

    private static BattleHero CreateHero(string inventoryId, TablaHeroes? table)
    {
        var id = inventoryId.StartsWith("HEROE_", StringComparison.OrdinalIgnoreCase)
            ? inventoryId.Substring("HEROE_".Length).ToLowerInvariant()
            : inventoryId.ToLowerInvariant();
        var stats = table?.Heroes?.FirstOrDefault(h => h.Id == id);
        if (stats == null) throw new Exception($"No hay estadísticas para {inventoryId} en tabla_heroes.");
        return new BattleHero { Id = inventoryId, Vida = stats.Vida, VidaRestante = stats.Vida,
            Ataque = stats.Ataque, Defensa = stats.Defensa, Velocidad = stats.Velocidad };
    }

    private static BattleHero CreateNpcHero(HeroeEstadisticas stats)
    {
        if (stats == null || stats.Vida <= 0)
            throw new Exception("La configuración del rival contiene un combatiente no válido.");
        return new BattleHero { Id = stats.Id, Vida = stats.Vida, VidaRestante = stats.Vida,
            Ataque = stats.Ataque, Defensa = stats.Defensa, Velocidad = stats.Velocidad };
    }

    private static RivalNpc CreateDemoRival() => new()
    {
        Id = DemoRivalId,
        Nombre = "Rival de demostración",
        Equipo = new List<HeroeEstadisticas>
        {
            new() { Id = "NPC_GUARDIA_DEMO", Vida = 85, Ataque = 12, Defensa = 4, Velocidad = 7 }
        },
        RecompensaOro = 50,
        RecompensaTrofeos = 3
    };

    private static void AddCurrency(SaldosJugador balances, string id, int amount)
    {
        var currency = balances.Monedas.FirstOrDefault(m => m.Id == id);
        if (currency == null)
        {
            currency = new MonedaSaldo { Id = id, Cantidad = 0 };
            balances.Monedas.Add(currency);
        }
        currency.Cantidad = checked(currency.Cantidad + amount);
    }

    private static int CurrencyAmount(SaldosJugador balances, string id) =>
        balances.Monedas.FirstOrDefault(m => m.Id == id)?.Cantidad ?? 0;

    private static void RequirePlayer(IExecutionContext context)
    {
        if (string.IsNullOrWhiteSpace(context.PlayerId))
            throw new Exception("Se requiere una sesión de jugador autenticada.");
    }

    private static void RequireOperationId(string id)
    {
        if (!Guid.TryParse(id, out _)) throw new Exception("idOperacion debe ser un GUID válido.");
    }

    private static HttpStatusCode? StatusOf(ApiException exception) => exception.Response?.StatusCode;

    private sealed class PlayerState
    {
        public SaldosJugador Balances = new();
        public InventarioJugador Inventory = new();
        public bool HasBalances;
        public bool HasInventory;
        public List<OperacionCompra> Operations = new();
        public ProgresoJugador? Progress;
        public Dictionary<string, string?> WriteLocks = new();
    }
}

public sealed class ResultadoCompra
{
    [JsonProperty("aceptada")]
    public bool Aceptada { get; set; }
    [JsonProperty("repetida")]
    public bool Repetida { get; set; }
    [JsonProperty("idOperacion")]
    public string IdOperacion { get; set; } = "";
    [JsonProperty("mensaje")]
    public string Mensaje { get; set; } = "";
    [JsonProperty("idItem")]
    public string IdItem { get; set; } = "";
    [JsonProperty("saldoResultante")]
    public int SaldoResultante { get; set; }
    public static ResultadoCompra Rechazo(string operationId, string message) =>
        new() { Aceptada = false, Repetida = false, IdOperacion = operationId, Mensaje = message };
    public ResultadoCompra Clone() => (ResultadoCompra)MemberwiseClone();
}

public sealed class OperacionCompra { public string Id { get; set; } = ""; public ResultadoCompra Result { get; set; } = new(); }
public sealed class CatalogoEconomia { public List<MonedaCatalogo>? Monedas { get; set; } public List<OfertaCompra>? Compras { get; set; } }
public sealed class MonedaCatalogo { public string Id { get; set; } = ""; public int Inicial { get; set; } }
public sealed class OfertaCompra
{
    public string Id { get; set; } = ""; public string CuestaMoneda { get; set; } = "";
    public int CuestaCantidad { get; set; } public string EntregaItem { get; set; } = "";
    public int EntregaCantidad { get; set; } = 1;
}
public sealed class SaldosJugador { public int Version { get; set; } = 1; public List<MonedaSaldo> Monedas { get; set; } = new(); }
public sealed class MonedaSaldo { public string Id { get; set; } = ""; public int Cantidad { get; set; } }
public sealed class InventarioJugador { public int Version { get; set; } = 1; public List<string> Objetos { get; set; } = new(); public List<string> Heroes { get; set; } = new(); }
public sealed class TablaHeroes { public List<HeroeEstadisticas>? Heroes { get; set; } }
public sealed class HeroeEstadisticas
{
    public string Id { get; set; } = ""; public int Vida { get; set; }
    public int Ataque { get; set; } public int Defensa { get; set; } public int Velocidad { get; set; }
}
public sealed class TablaRivales { public List<RivalNpc>? Rivales { get; set; } }
public sealed class RivalNpc
{
    public string Id { get; set; } = ""; public string Nombre { get; set; } = "";
    public List<HeroeEstadisticas>? Equipo { get; set; } public int RecompensaOro { get; set; } public int RecompensaTrofeos { get; set; }
}
public sealed class ProgresoJugador
{
    [JsonProperty("ganados")] public int Ganados { get; set; }
    [JsonProperty("perdidos")] public int Perdidos { get; set; }
    [JsonProperty("trofeos")] public int Trofeos { get; set; }
    [JsonProperty("experienciaTotal")] public int ExperienciaTotal { get; set; }
    [JsonProperty("nivelCuenta")] public int NivelCuenta { get; set; } = 1;
    [JsonProperty("experienciaSiguienteNivel")] public int ExperienciaSiguienteNivel { get; set; }
    [JsonProperty("heroes")] public List<ProgresoHeroe> Heroes { get; set; } = new();
}
public sealed class ProgresoHeroe
{
    [JsonProperty("id")] public string Id { get; set; } = "";
    [JsonProperty("nivel")] public int Nivel { get; set; } = 1;
    [JsonProperty("experiencia")] public int Experiencia { get; set; }
}
public sealed class LiveOpsOverrides
{
    public bool Activo { get; set; }
    public string EventoId { get; set; } = "";
    public List<OfertaLiveOps> Ofertas { get; set; } = new();
    public List<BotinLiveOps> Loot { get; set; } = new();
}
public sealed class OfertaLiveOps { public string Id { get; set; } = ""; public int? CuestaCantidad { get; set; } }
public sealed class BotinLiveOps { public string Id { get; set; } = ""; public int? RecompensaOro { get; set; } public int? RecompensaTrofeos { get; set; } }

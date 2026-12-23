using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FanLed.Domain;

namespace FanLed.Storage;

public static class AppPaths
{
    public static string Root { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanLedControl");

    public static string Profiles => Path.Combine(Root, "profiles");
    public static string Settings => Path.Combine(Root, "settings.json");
    public static string HistoryDb => Path.Combine(Root, "history.db");
    public static string Logs => Path.Combine(Root, "logs");
}

/// <summary>Variantes do widget (plano, seção 11).</summary>
public enum WidgetLayout { Expanded, Vertical, Horizontal }

public sealed class WidgetSettings
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Opacity { get; set; } = 0.92;
    public bool Topmost { get; set; } = true;
    /// <summary>Legado (v0.2): convertido para <see cref="Layout"/> = Vertical.</summary>
    public bool Compact { get; set; }
    public WidgetLayout Layout { get; set; } = WidgetLayout.Expanded;
    /// <summary>Escala 1,0–2,5 (100–250%).</summary>
    public double Scale { get; set; } = 1.0;
    /// <summary>Acessibilidade: fundo opaco, sem transparência.</summary>
    public bool NoTransparency { get; set; }
    public bool ShowChart { get; set; } = true;
    public bool ShowGroups { get; set; } = true;
    public int ChartMinutes { get; set; } = 10;
    public bool Visible { get; set; } = true;
    public List<ThermalRole> VisibleRoles { get; set; } = [.. ThermalRoles.Temperatures];
}

public enum ConnectionController { Unknown, MotherboardHeader, MsiEz120, CoolerPump }
public enum ConnectionSignal { Unknown, Pwm, Dc }
public enum MappingState { Unmapped, Declared, Confirmed }

/// <summary>
/// Ficha física de um grupo (plano, seções 12 e 18): onde está ligado, sinal, tach e estado.
/// Somente documentação/leitura: nada aqui habilita escrita em hardware.
/// </summary>
public sealed class ChannelConnection
{
    public string GroupId { get; set; } = "";
    public ConnectionController Controller { get; set; } = ConnectionController.Unknown;
    /// <summary>Nome do header/porta, ex.: "SYS_FAN2" ou "EZ120 · porta 1".</summary>
    public string Connector { get; set; } = "";
    public ConnectionSignal Signal { get; set; } = ConnectionSignal.Unknown;
    /// <summary>Sensor de RPM (tach) que representa o grupo; null = sem tach disponível.</summary>
    public string? TachSensorId { get; set; }
    /// <summary>Headers extras do mesmo grupo (ex.: base com 3 fans em 3 headers). O RPM do grupo é a média dos tachs válidos.</summary>
    public List<string> ExtraTachSensorIds { get; set; } = [];
    public bool Splitter { get; set; }
    public MappingState State { get; set; } = MappingState.Unmapped;
    public string Notes { get; set; } = "";

    /// <summary>Todos os tachs do grupo: principal primeiro, depois os extras, sem repetição.</summary>
    public IEnumerable<string> Tachs() =>
        (TachSensorId is null ? ExtraTachSensorIds : ExtraTachSensorIds.Prepend(TachSensorId)).Where(t => !string.IsNullOrEmpty(t)).Distinct();
}

/// <summary>Configuração da máquina: vínculos físicos ficam fora dos perfis.</summary>
public sealed class MachineSettings
{
    public int SchemaVersion { get; set; } = 2;
    public string ActiveProfileId { get; set; } = "equilibrado";
    public List<SensorBinding> Bindings { get; set; } = [];
    public WidgetSettings Widget { get; set; } = new();
    public List<ChannelConnection> Connections { get; set; } = [];
    public int HistoryRetentionHours { get; set; } = 24;
    public long HistoryMaxBytes { get; set; } = 1L << 30;
    public bool HistoryEnabled { get; set; } = true;
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters =
        {
            // Modos retirados na 1.6.0: perfis antigos ou importados continuam abrindo, no modo equivalente.
            new RetiredEnumConverter<LightingEffect>("PerZone", LightingEffect.Thermal),
            new RetiredEnumConverter<LightingMode>("NormalizedMargin", LightingMode.ComponentTemperature),
            new JsonStringEnumConverter(),
        },
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Lê um valor que não existe mais como o substituto; qualquer outro nome desconhecido continua sendo erro.</summary>
    private sealed class RetiredEnumConverter<T>(string retired, T replacement) : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var name = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            if (string.Equals(name, retired, StringComparison.OrdinalIgnoreCase)) return replacement;
            return name is not null && !char.IsAsciiDigit(name.FirstOrDefault()) && Enum.TryParse<T>(name, ignoreCase: true, out var v)
                ? v : throw new JsonException($"Valor inválido para {typeof(T).Name}: {name ?? reader.TokenType.ToString()}");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
    }

    /// <summary>Grava em arquivo temporário, sincroniza e substitui atomicamente; mantém .bak.</summary>
    public static void WriteAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, value, Options);
                fs.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
            else File.Move(tmp, path);
        }
        catch
        {
            // Não deixa um .tmp vazio/parcial para trás (o arquivo original continua intacto).
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Lê sem travar quem grava (app e serviço usam os mesmos arquivos). Se pegar o arquivo no meio de uma troca, tenta de novo.
    /// </summary>
    public static T? Read<T>(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<T>(fs, Options);
            }
            catch (IOException) when (attempt < 5) { Thread.Sleep(20 * attempt); }
        }
    }
}

public sealed class SettingsStore
{
    public MachineSettings Load()
    {
        foreach (var candidate in new[] { AppPaths.Settings, AppPaths.Settings + ".bak" })
        {
            try
            {
                if (File.Exists(candidate) && Json.Read<MachineSettings>(candidate) is { } s) return Migrate(s);
            }
            catch (JsonException) { /* tenta o backup */ }
        }
        return new MachineSettings();
    }

    public void Save(MachineSettings settings) => Json.WriteAtomic(AppPaths.Settings, settings);

    private static MachineSettings Migrate(MachineSettings s)
    {
        if (s.SchemaVersion < 2)
        {
            if (s.Widget.Compact) s.Widget.Layout = WidgetLayout.Vertical;
            s.Widget.Compact = false;
            s.SchemaVersion = 2;
        }
        s.Widget.Scale = Math.Clamp(s.Widget.Scale, 1.0, 2.5);
        return s;
    }
}

public sealed class ProfileConflictException(string message) : Exception(message);

/// <summary>
/// Perfis versionados. Salvar exige validação e versão esperada (compare-and-swap):
/// uma janela antiga não sobrescreve um perfil novo.
/// </summary>
public sealed class ProfileStore
{
    private static string PathFor(string id) => Path.Combine(AppPaths.Profiles, id + ".json");

    public IReadOnlyList<Profile> LoadAll()
    {
        Directory.CreateDirectory(AppPaths.Profiles);
        if (!Directory.EnumerateFiles(AppPaths.Profiles, "*.json").Any())
            foreach (var p in DefaultProfiles.All()) Json.WriteAtomic(PathFor(p.Id), p);

        var list = new List<Profile>();
        foreach (var file in Directory.EnumerateFiles(AppPaths.Profiles, "*.json"))
        {
            var p = TryLoad(file) ?? TryLoad(file + ".bak");
            if (p is not null && ProfileValidator.Validate(p).IsValid) list.Add(p);
        }
        return list.OrderBy(p => p.Name).ToList();
    }

    private static Profile? TryLoad(string file)
    {
        try { return File.Exists(file) ? Json.Read<Profile>(file) : null; }
        catch (JsonException) { return null; }
    }

    // O Id vira nome de arquivo: um perfil importado não pode apontar para fora da pasta de perfis.
    private static bool IsSafeId(string id) => id.Length is > 0 and <= 80 && id.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_');

    /// <summary>Salva e retorna o perfil com a versão incrementada.</summary>
    public Profile Save(Profile profile, int expectedVersion)
    {
        var validation = ProfileValidator.Validate(profile);
        if (!validation.IsValid)
            throw new InvalidOperationException("Perfil inválido:" + Environment.NewLine + validation);

        var path = PathFor(profile.Id);
        if (TryLoad(path) is { } current && current.Version != expectedVersion)
            throw new ProfileConflictException($"Perfil '{profile.Name}' mudou (versão em disco {current.Version}, esperada {expectedVersion}).");

        var copy = Clone(profile);
        copy.Version = expectedVersion + 1;
        Json.WriteAtomic(path, copy);
        return copy;
    }

    /// <summary>Versão anterior gravada (.bak), usada para comparar e reverter.</summary>
    public Profile? LoadPrevious(string id) => TryLoad(PathFor(id) + ".bak");

    /// <summary>Remove o perfil (mantém uma cópia .deleted para recuperação manual).</summary>
    public void Delete(string id)
    {
        var path = PathFor(id);
        if (!File.Exists(path)) return;
        File.Copy(path, path + ".deleted", overwrite: true);
        File.Delete(path);
        if (File.Exists(path + ".bak")) File.Delete(path + ".bak");
    }

    /// <summary>Cria uma cópia com Id novo e versão 1.</summary>
    public Profile Duplicate(Profile source, string newName)
    {
        var copy = Clone(source);
        var baseId = Slug(newName);
        var id = baseId;
        for (int i = 2; File.Exists(PathFor(id)); i++) id = $"{baseId}-{i}";
        copy.Id = id;
        copy.Name = newName;
        copy.Version = 1;
        return Save(copy, 0);
    }

    /// <summary>Recria perfis padrão ausentes sem tocar nos existentes.</summary>
    public int RestoreMissingDefaults()
    {
        int n = 0;
        foreach (var p in DefaultProfiles.All())
            if (!File.Exists(PathFor(p.Id))) { Json.WriteAtomic(PathFor(p.Id), p); n++; }
        return n;
    }

    public static string Slug(string name)
    {
        var norm = name.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder();
        foreach (var ch in norm)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-');
        }
        var slug = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        return slug.Length == 0 ? "perfil" : slug;
    }

    public static Profile Clone(Profile p) =>
        JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(p, Json.Options), Json.Options)!;

    public void Export(Profile p, string path) => Json.WriteAtomic(path, p);

    public Profile Import(string path)
    {
        var p = Json.Read<Profile>(path) ?? throw new InvalidDataException("Arquivo de perfil vazio");
        var v = ProfileValidator.Validate(p);
        if (!v.IsValid) throw new InvalidDataException("Perfil importado inválido:" + Environment.NewLine + v);
        if (!IsSafeId(p.Id)) p.Id = Slug(p.Id.Length > 0 ? p.Id : p.Name);
        return p;
    }
}

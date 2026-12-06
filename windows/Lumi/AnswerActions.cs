using System;
using System.Collections.Generic;
using System.Text;
using Lumi.Rag;

namespace Lumi;

public sealed record RolePreset(string Id, string Name, string Instruction)
{
    internal const string DefaultId = "default";

    internal static IEnumerable<RolePreset> BuiltIn()
    {
        yield return new(DefaultId, AnswerText.Localize("Default", "По умолчанию", "Standard", "Predeterminado", "Par défaut"), "");
        yield return new("code-review", AnswerText.Localize("Code Review", "Ревью кода", "Code-Review", "Revisión de código", "Revue de code"),
            "Review the code for concrete bugs and regressions. Prioritize findings by severity, cite relevant locations when available, and suggest focused fixes.");
        yield return new("fix-refactor", AnswerText.Localize("Fix & Refactor", "Правки и рефакторинг", "Korrigieren und refaktorieren", "Corregir y refactorizar", "Corriger et refactoriser"),
            "Propose the smallest correct fix. Preserve existing behavior outside the requested change, and explain how to verify it.");
        yield return new("concise", AnswerText.Localize("Concise", "Кратко", "Kurz", "Conciso", "Concis"),
            "Give the shortest accurate answer. Keep essential caveats and steps; omit introductions and repetition.");
        yield return new("translate", AnswerText.Localize("Translate", "Перевод", "Übersetzen", "Traducir", "Traduire"),
            "Translate the supplied text into the requested language, asking for the target if unclear. Preserve meaning, tone, formatting, code and links.");
    }

    internal static string AppendInstruction(string baseline, string? instruction) =>
        string.IsNullOrWhiteSpace(instruction) ? baseline : baseline + "\n\nActive role instruction:\n" + instruction;
}

internal static class AnswerText
{
    internal static string Role => Localize("Role", "Роль", "Rolle", "Rol", "Rôle");
    internal static string Copy => Localize("Copy Markdown", "Копировать Markdown", "Markdown kopieren", "Copiar Markdown", "Copier en Markdown");
    internal static string RagShortcut => Localize(
        "Ctrl+Shift+V: ask about the selection or clipboard", "Ctrl+Shift+V: спросить о выделении или буфере",
        "Strg+Umschalt+V: Auswahl oder Zwischenablage befragen", "Ctrl+Mayús+V: preguntar sobre la selección o el portapapeles",
        "Ctrl+Maj+V : interroger la sélection ou le presse-papiers");
    internal static string Copied => Localize("Copied", "Скопировано", "Kopiert", "Copiado", "Copié");
    internal static string CopyFailed => Localize("Copy failed", "Не удалось скопировать", "Kopieren fehlgeschlagen", "No se pudo copiar", "Échec de la copie");
    internal static string AskClaudeWithWeb => Localize(
        "Ask Claude with web access", "Спросить Claude с веб-доступом", "Claude mit Webzugriff fragen",
        "Preguntar a Claude con acceso web", "Interroger Claude avec accès au Web");
    internal static string SearchResults => Localize(
        "Search results", "Результаты поиска", "Suchergebnisse", "Resultados de búsqueda", "Résultats de recherche");
    internal static string FilesIndexPending => Localize(
        "Your files are being indexed. Try again when the index is ready.",
        "Идёт индексация файлов. Повторите запрос, когда индекс будет готов.",
        "Deine Dateien werden indiziert. Versuche es erneut, sobald der Index bereit ist.",
        "Se están indexando tus archivos. Vuelve a intentarlo cuando el índice esté listo.",
        "Vos fichiers sont en cours d’indexation. Réessayez lorsque l’index sera prêt.");
    internal static string ApiAddressRequirement => Localize(
        "Use an HTTPS address. HTTP is allowed only for loopback addresses such as localhost.",
        "Укажите адрес HTTPS. HTTP разрешён только для loopback-адресов, например localhost.",
        "Verwende eine HTTPS-Adresse. HTTP ist nur für Loopback-Adressen wie localhost erlaubt.",
        "Usa una dirección HTTPS. HTTP solo se permite para direcciones de bucle local como localhost.",
        "Utilisez une adresse HTTPS. HTTP est réservé aux adresses de bouclage comme localhost.");

    internal const string OpenCodeTitle = "OpenCode";
    internal static string NoteOpenCode => Localize("default CLI model", "модель по умолчанию в CLI", "CLI-Standardmodell", "modelo predeterminado de la CLI", "modèle par défaut de la CLI");
    internal static string ErrNoOpenCode => Localize("OpenCode CLI not found. Install it from https://opencode.ai/download.", "OpenCode CLI не найден. Установите его с https://opencode.ai/download.", "OpenCode CLI nicht gefunden. Installation: https://opencode.ai/download.", "No se encontró OpenCode CLI. Instálalo desde https://opencode.ai/download.", "OpenCode CLI introuvable. Installez-le depuis https://opencode.ai/download.");
    internal static string ErrOpenCode(string detail) =>
        Localize("OpenCode returned an error: {0}", "OpenCode вернул ошибку: {0}", "OpenCode meldete einen Fehler: {0}", "OpenCode devolvió un error: {0}", "OpenCode a renvoyé une erreur : {0}").Replace("{0}", detail);

    internal static string Localize(string en, string ru, string de, string es, string fr) =>
        Lang.Index switch { 1 => ru, 2 => de, 3 => es, 4 => fr, _ => en };
}

internal sealed record AnswerContext(string Question, string Model, RolePreset Role)
{
    internal string ToMarkdown(string answer, bool complete, IReadOnlyList<RagHit> sources)
    {
        var markdown = new StringBuilder("# Lumi\n\n## Prompt\n\n");
        AppendLiteral(markdown, Question);
        markdown.Append("## Context\n\n");
        AppendLiteral(markdown, $"Model: {Model}\nRole: {Role.Name}");
        if (!string.IsNullOrWhiteSpace(Role.Instruction))
        {
            markdown.Append("### Role instruction\n\n");
            AppendLiteral(markdown, Role.Instruction);
        }
        if (sources.Count > 0)
        {
            markdown.Append("### Sources\n\n");
            markdown.Append(RagPrompt.FormatSourcesMarkdown(sources)).Append("\n\n");
        }
        return markdown.Append(complete ? "## Answer\n\n" : "## Answer (partial)\n\n").Append(answer).Append('\n').ToString();
    }

    private static void AppendLiteral(StringBuilder markdown, string text)
    {
        var longest = 2;
        var run = 0;
        foreach (var ch in text)
        {
            run = ch == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        var fence = new string('`', longest + 1);
        markdown.Append(fence).Append('\n').Append(text).Append('\n').Append(fence).Append("\n\n");
    }
}

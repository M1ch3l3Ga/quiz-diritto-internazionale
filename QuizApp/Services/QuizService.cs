using System.Net.Http.Json;
using Microsoft.AspNetCore.Components.WebAssembly.Http;
using QuizApp.Models;

namespace QuizApp.Services;

/// <summary>Banca dati delle domande, composizione delle sessioni e calcolo delle statistiche.</summary>
public sealed class QuizService(HttpClient http, AppConfig config)
{
    /// <summary>Quota massima della sessione riservata alle domande sbagliate in passato.</summary>
    private const double ReviewShare = 0.4;

    /// <summary>Risposte giuste consecutive, dopo l'ultimo errore, perché una domanda esca dal ripasso.</summary>
    public const int MasteryStreak = 2;

    /// <summary>Valore speciale del menu «Argomento»: sessione con le sole domande da ripassare.</summary>
    public const string ReviewTopic = "__errori__";

    private List<Question>? _questions;

    /// <summary>Domande per sessione.</summary>
    public int Count => config.QuestionsPerSession;

    public async Task<IReadOnlyList<Question>> GetQuestionsAsync()
    {
        if (_questions is not null) return _questions;
        // NoCache: il browser chiede sempre al server se il file è cambiato (risposta 304 se è uguale),
        // così le domande aggiornate compaiono subito invece che dopo i 10 minuti di cache di GitHub Pages.
        using var request = new HttpRequestMessage(HttpMethod.Get, "data/questions.json");
        request.SetBrowserRequestCache(BrowserRequestCache.NoCache);
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        _questions = await response.Content.ReadFromJsonAsync<List<Question>>() ?? new();
        return _questions;
    }

    public async Task<IReadOnlyList<string>> GetTopicsAsync() =>
        (await GetQuestionsAsync()).Select(q => q.Topic).Distinct().ToList();

    /// <summary>
    /// Sceglie le domande della sessione:
    /// 1) solo quando non restano domande mai viste, fino al 40% tra quelle da ripassare
    ///    (sbagliate e non ancora risposte giuste <see cref="MasteryStreak"/> volte di fila dopo l'ultimo errore);
    /// 2) le domande mai viste, che hanno la precedenza;
    /// 3) poi quelle da ripassare e infine le altre, partendo da quelle viste meno di recente.
    /// Con <paramref name="topic"/> = <see cref="ReviewTopic"/> la sessione contiene solo domande da ripassare.
    /// Le opzioni di ogni domanda vengono rimescolate.
    /// </summary>
    public async Task<List<SessionQuestion>> BuildSessionAsync(IReadOnlyList<AnswerRecord> history, string? topic = null)
    {
        var toReview = ToReview(history);
        var all = (await GetQuestionsAsync())
            .Where(q => topic is null || (topic == ReviewTopic ? toReview.Contains(q.Id) : q.Topic == topic))
            .ToList();
        var count = Math.Min(config.QuestionsPerSession, all.Count);

        var last = history
            .GroupBy(a => a.QuestionId)
            .ToDictionary(g => g.Key, g => g.OrderBy(a => a.AnsweredAt).Last());

        var wrong = Shuffle(all.Where(q => toReview.Contains(q.Id)));
        var unseen = Shuffle(all.Where(q => !last.ContainsKey(q.Id)));
        var seenOk = Shuffle(all.Where(q => last.ContainsKey(q.Id) && !toReview.Contains(q.Id)))
            .OrderBy(q => last[q.Id].AnsweredAt.Date) // prima quelle viste da più tempo
            .ToList();

        // Finché restano domande mai viste la sessione propone prima quelle:
        // il ripasso degli errori entra solo per completarla (o con l'argomento «Risposte errate»).
        var reviewQuota = unseen.Count == 0 ? (int)Math.Round(count * ReviewShare) : 0;
        var picked = new List<Question>();
        picked.AddRange(wrong.Take(reviewQuota));
        foreach (var pool in new[] { unseen, wrong, seenOk })
            picked.AddRange(pool.Where(q => !picked.Contains(q)).Take(count - picked.Count));

        return Shuffle(picked).Select(ToSessionQuestion).ToList();
    }

    public static SessionQuestion ToSessionQuestion(Question q)
    {
        var order = Shuffle(Enumerable.Range(0, q.Options.Count));
        return new SessionQuestion
        {
            Source = q,
            Options = order.Select(i => q.Options[i]).ToList(),
            CorrectIndex = order.IndexOf(q.Answer),
        };
    }

    public static List<TopicStat> TopicStats(IEnumerable<AnswerRecord> answers, IEnumerable<string> topics)
    {
        var byTopic = answers.GroupBy(a => a.Topic).ToDictionary(g => g.Key, g => g.ToList());
        return topics.Select(t => byTopic.TryGetValue(t, out var l)
                ? new TopicStat { Topic = t, Answered = l.Count, Correct = l.Count(a => a.Correct) }
                : new TopicStat { Topic = t })
            .ToList();
    }

    /// <summary>
    /// Domande da ripassare: sbagliate almeno una volta e, dopo l'ultimo errore,
    /// non ancora risposte giuste <see cref="MasteryStreak"/> volte di fila.
    /// </summary>
    public static HashSet<string> ToReview(IEnumerable<AnswerRecord> answers) =>
        answers.GroupBy(a => a.QuestionId)
            .Where(g =>
            {
                var ordered = g.OrderBy(a => a.AnsweredAt).ToList();
                var lastWrong = ordered.FindLastIndex(a => !a.Correct);
                return lastWrong >= 0 && ordered.Count - 1 - lastWrong < MasteryStreak;
            })
            .Select(g => g.Key)
            .ToHashSet();

    /// <summary>
    /// Numero di domande da ripassare (vedi <see cref="ToReview"/>), contando solo quelle ancora presenti
    /// nella banca dati: le domande sostituite restano nello storico ma non vanno più ripassate.
    /// </summary>
    public static int PendingErrors(IEnumerable<AnswerRecord> answers, IEnumerable<Question> questions)
    {
        var ids = questions.Select(q => q.Id).ToHashSet();
        return ToReview(answers).Count(ids.Contains);
    }

    private static List<T> Shuffle<T>(IEnumerable<T> items)
    {
        var list = items.ToList();
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        return list;
    }
}

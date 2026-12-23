namespace SpikingNet.Core;

/// <summary>
/// Гиппокамп с механизмом яркости. Запоминает паттерны состояния
/// (позиция, еда, энергия) в виде разреженных энграмм. Яркость
/// зависит от новизны и изменения гомеостаза. Тусклые забываются.
/// </summary>
public sealed class Hippocampus
{
    public Region Region { get; }
    public Network Net { get; }

    // Нейроны гиппокампа (population)
    private readonly Neuron[] _neurons;
    private readonly int _populationSize;

    // Текущий паттерн (индексы активных нейронов)
    private readonly List<int> _currentPattern = new();

    // Сохранённые энграммы
    public sealed class Engram
    {
        public int[] Pattern;           // индексы нейронов
        public double Salience;         // яркость (0..1)
        public double Discomfort;       // дискомфорт в момент запоминания
        public double AgentX;           // для отладки
        public double FoodX;
        public double Energy;
        public long Tick;               // когда запомнили
    }

    private readonly List<Engram> _engrams = new();
    public IReadOnlyList<Engram> Engrams => _engrams;

    // Параметры
    public double NoveltyThreshold { get; set; } = 0.4;   // порог новизны
    public double EngramSalienceThreshold { get; set; } = 0.3;  // ниже — не записываем
    public double ForgettingRate { get; set; } = 0.0001;  // забывание за такт
    public double DiscomfortDeltaWindow { get; set; } = 100;  // окно для ΔDiscomfort

    // Для вычисления ΔDiscomfort
    private double _lastDiscomfort;
    private long _lastDiscomfortTick;
    private double _smoothedDiscomfort;

    public Hippocampus(Network net, Region region, int populationSize = 100)
    {
        Net = net;
        Region = region;
        _populationSize = populationSize;
        _neurons = new Neuron[populationSize];

        for (int i = 0; i < populationSize; i++)
        {
            _neurons[i] = net.AddNeuron(region, $"Hippo-{i}");
            _neurons[i].Threshold = 0.5;
            _neurons[i].BaseThreshold = 0.5;
            _neurons[i].Decay = 0.85;
        }

        // Рекуррентные связи внутри гиппокампа (для pattern completion)
        // Разреженные: каждый нейрон связан с 5 случайными
        var rng = new Random(42);
        for (int i = 0; i < populationSize; i++)
        {
            for (int k = 0; k < 5; k++)
            {
                int j = rng.Next(populationSize);
                if (i == j) continue;
                net.Connect(_neurons[i], _neurons[j], 0.15, 1);
            }
        }
    }

    /// <summary>
    /// Кодирует входной вектор в паттерн активности гиппокампа.
    /// Вход: [agentX, foodX, energy, discomfort] в нормализованном виде (0..1).
    /// </summary>
    public void Encode(double agentX, double foodX, double energy, double discomfort)
    {
        _currentPattern.Clear();

        // Хешируем вход в индексы нейронов (разреженное кодирование)
        // Комбинация значений даёт уникальный набор индексов
        int baseHash = Hash(agentX, foodX, energy);
        var rng = new Random(baseHash);

        int activeCount = 8;  // 8 из 100 нейронов = 8% активных
        var used = new HashSet<int>();
        for (int k = 0; k < activeCount; k++)
        {
            int idx = rng.Next(_populationSize);
            if (used.Add(idx))
                _currentPattern.Add(idx);
        }

        // Стимулируем выбранные нейроны
        foreach (int idx in _currentPattern)
        {
            _neurons[idx].Potential = 0.6;  // прямой стимул
            _neurons[idx].SpikedThisTick = true;
            _neurons[idx].TotalSpikes++;
        }

        // Обновляем сглаженный дискомфорт
        _smoothedDiscomfort = _smoothedDiscomfort * 0.99 + discomfort * 0.01;

        // Считаем новизну
        double novelty = ComputeNovelty();

        // ΔDiscomfort за окно
        double deltaDisc = Math.Abs(discomfort - _lastDiscomfort) / Math.Max(0.1, DiscomfortDeltaWindow);
        if (deltaDisc > 1.0) deltaDisc = 1.0;

        // Яркость
        double salience = 0.6 * novelty + 0.4 * deltaDisc;

        // Если достаточно ярко — записываем
        if (salience >= EngramSalienceThreshold)
        {
            _engrams.Add(new Engram
            {
                Pattern = _currentPattern.ToArray(),
                Salience = salience,
                Discomfort = discomfort,
                AgentX = agentX,
                FoodX = foodX,
                Energy = energy,
                Tick = Net.Neurons[0].TotalSpikes,  // заглушка, лучше передавать tick
            });
        }

        _lastDiscomfort = discomfort;
    }

    /// <summary>Новизна: насколько текущий паттерн отличается от всех сохранённых.</summary>
    private double ComputeNovelty()
    {
        if (_engrams.Count == 0) return 1.0;

        double bestOverlap = 0;
        foreach (var engram in _engrams)
        {
            double overlap = Overlap(_currentPattern, engram.Pattern);
            if (overlap > bestOverlap) bestOverlap = overlap;
        }

        // Новизна = 1 - максимальное сходство
        return 1.0 - bestOverlap;
    }

    private static double Overlap(List<int> a, int[] b)
    {
        int intersect = 0;
        foreach (int x in a)
            if (Array.IndexOf(b, x) >= 0) intersect++;

        int union = a.Count + b.Length - intersect;
        if (union == 0) return 0;
        return (double)intersect / union;  // Jaccard
    }

    /// <summary>Забывание: раз в N тактов ослабляет все энграммы.</summary>
    public void Forget(long tick)
    {
        // Раз в 100 тактов
        if (tick % 100 != 0) return;

        for (int i = _engrams.Count - 1; i >= 0; i--)
        {
            var e = _engrams[i];
            e.Salience -= ForgettingRate * 100;  // пропорционально пропущенным тактам

            if (e.Salience < 0.05)
                _engrams.RemoveAt(i);  // полностью забыто
        }
    }

    /// <summary>Воспроизведение: если паттерн похож на сохранённый — вернуть его.</summary>
    public Engram? Recall(double agentX, double foodX, double energy)
    {
        // Кодируем запрос
        int baseHash = Hash(agentX, foodX, energy);
        var rng = new Random(baseHash);
        var query = new List<int>();
        for (int k = 0; k < 8; k++)
            query.Add(rng.Next(_populationSize));

        // Ищем наиболее похожую энграмму
        Engram? best = null;
        double bestOverlap = 0;
        foreach (var e in _engrams)
        {
            double ov = Overlap(query, e.Pattern);
            if (ov > bestOverlap)
            {
                bestOverlap = ov;
                best = e;
            }
        }

        return bestOverlap > 0.5 ? best : null;
    }

    private static int Hash(double a, double b, double c)
    {
        // Квантуем, чтобы близкие значения давали одинаковый хеш
        int qa = (int)(a * 10);
        int qb = (int)(b * 10);
        int qc = (int)(c * 10);
        return HashCode.Combine(qa, qb, qc);
    }

    public int EngramCount => _engrams.Count;
    public double AverageSalience => _engrams.Count == 0 ? 0 : _engrams.Average(e => e.Salience);
}
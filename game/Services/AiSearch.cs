using System.Diagnostics;
using Guandan.Models;

namespace Guandan.Services;

/// <summary>
/// 统一参数化 AI 搜索引擎：
/// - 基础 / 中级：按 AiParameters 直接调用拆牌规划与局势战术（零推演开销，毫秒级响应）；
/// - 高级：记牌 + 历史行为/贡牌约束推理 + 两阶段公共随机数（CRN）蒙特卡洛推演 + 配对差分提前收敛。
/// 严格只读取当前座位手牌与牌桌公开信息，绝不读取其他座位手牌。
/// </summary>
internal static class AiSearch
{
    private sealed class Candidate(Play? move, HandPlan rest, bool preferred)
    {
        public Play? Move { get; } = move;
        public HandPlan Rest { get; } = rest;
        public bool Preferred { get; } = preferred;
        public double Sum;
        public double SumSquares;
        public int Samples;
        public bool Active = true;
    }

    public static Play? Choose(AiTurn turn, AiParameters profile, CancellationToken token)
    {
        if (profile.SearchTimeScale <= 0)
            return AiTactics.Choose(turn, profile, token);

        var hand = turn.Hand;
        var level = turn.Level;
        var target = turn.Target;
        var legal = CardRules.LegalPlays(hand, level, target, token).ToArray();
        if (legal.Length == 0) return null;
        for (var i = 0; i < legal.Length; i++)
            if (legal[i].Cards.Length == hand.Length) return legal[i];

        CardCountView? counts = profile.UseCardCounting ? CardCountView.FromTurn(turn) : null;
        var plan = HandPlanner.Plan(hand, level, profile.PlannerBudget,
            profile.AllowTwoWildFlush, profile.ExactWildPairAlloc);
        var firstFinisher = turn.Finished.Count > 0 ? turn.Finished[0] : (Seat?)null;
        var view = new TableView(turn.Seat, level, target, turn.PreviousPlayer, turn.Remaining,
            turn.Passes, firstFinisher, turn.Finished.Count, counts);

        // 领出时若记牌可确认存在必胜兑现手（且无需优先送 1–3 张队友打双上），直接走必胜线
        if (target is null && profile.UseCardCounting
            && (!view.PartnerActive || view.PartnerRem > 3 || view.EnemyFinished)
            && AiTactics.FindUnstoppableWinLead(plan, view) is { } forcedWin)
            return AiTactics.Canonical(forcedWin, legal, level, null);

        var baseline = AiTactics.Canonical(AiTactics.Decide(hand, plan, view, profile, exact: true, token), legal, level, target);
        var candidates = BuildCandidates(hand, plan, legal, baseline, view, profile, token);
        if (candidates.Count <= 1) return candidates.Count == 0 ? baseline : candidates[0].Move;

        var world = WorldModel.Create(turn, profile);
        if (world is null) return baseline;

        var best = Simulate(world, candidates, turn, profile, token);
        return best is not null ? best.Move : baseline;
    }

    private static List<Candidate> BuildCandidates(Card[] hand, HandPlan plan, Play[] legal, Play? baseline,
        in TableView view, AiParameters profile, CancellationToken token)
    {
        var maxCandidates = Math.Max(4, profile.MaxCandidates);
        var list = new List<Candidate>(maxCandidates);
        var keys = new HashSet<string>();
        var level = view.Level;
        var target = view.Target;
        var subBudget = Math.Min(profile.PlannerBudget, HandPlanner.QuickBudget * 2);

        void Add(Play? move, bool preferred = false, HandPlan? knownRest = null)
        {
            if (list.Count >= maxCandidates || (move is null && target is null)) return;
            if (move is not null && !CardRules.Beats(move, target)) return;
            var key = move is null ? "pass" : $"{move.Kind}:{move.Power}:{string.Join(",", move.Cards.Select(card => card.Id).Order())}";
            if (!keys.Add(key)) return;
            token.ThrowIfCancellationRequested();
            list.Add(new Candidate(move, knownRest ?? RestPlan(move), preferred));
        }

        HandPlan RestPlan(Play? move)
        {
            if (move is null) return plan;
            for (var i = 0; i < plan.Groups.Count; i++)
            {
                var item = plan.Groups[i];
                if (item.Cards.Length != move.Cards.Length) continue;
                var allMatch = true;
                for (var a = 0; a < item.Cards.Length; a++)
                {
                    var id = item.Cards[a].Id;
                    var found = false;
                    for (var b = 0; b < move.Cards.Length; b++)
                        if (move.Cards[b].Id == id) { found = true; break; }
                    if (!found) { allMatch = false; break; }
                }
                if (allMatch) return plan.Without(item);
            }
            return HandPlanner.Plan(AiTactics.Without(hand, move.Cards), level, subBudget,
                profile.AllowTwoWildFlush, profile.ExactWildPairAlloc);
        }

        // 1. 战术基线 + 过牌
        Add(baseline, preferred: true);
        if (target is not null) Add(null);

        // 2. 拆牌规划中的分组（领出时按牌型去重：同类保留最小、中等与最大代表，避免 6 张散单占满候选池）
        if (target is null)
        {
            foreach (var byKind in plan.Groups.Where(g => CardRules.Tier(g) == 0).GroupBy(g => g.Kind))
            {
                var arr = byKind.OrderBy(g => g.Power).ToArray();
                Add(AiTactics.Canonical(arr[0], legal, level, null));
                if (arr.Length >= 3) Add(AiTactics.Canonical(arr[arr.Length / 2], legal, level, null));
                if (arr.Length >= 2) Add(AiTactics.Canonical(arr[^1], legal, level, null));
            }
            foreach (var bomb in plan.Groups.Where(g => CardRules.Tier(g) > 0).OrderBy(g => CardRules.Tier(g)).ThenBy(g => g.Power).Take(2))
                Add(AiTactics.Canonical(bomb, legal, level, null));
        }
        else
        {
            foreach (var group in plan.Groups)
                if (CardRules.Beats(group, target))
                    Add(AiTactics.Canonical(group, legal, level, target));
        }

        // 3. 非规划内的优质普通牌型（按余牌拆牌质量挑出真正好的拆牌/顶牌/换牌型方案）
        var normal = legal.Where(play => CardRules.Tier(play) == 0).ToArray();
        if (target is null)
        {
            foreach (var kindGroup in normal.GroupBy(play => play.Kind))
                Add(kindGroup.MinBy(play => (AiTactics.CountWilds(play.Cards, level), play.Power)));
        }
        else
        {
            var ordered = normal.OrderBy(play => play.Power).ToArray();
            if (ordered.Length > 0)
            {
                var sampleIndices = new List<int>(10);
                for (var i = 0; i < Math.Min(5, ordered.Length); i++) sampleIndices.Add(i);
                if (ordered.Length > 7) sampleIndices.Add(ordered.Length / 2);
                for (var i = Math.Max(5, ordered.Length - 2); i < ordered.Length; i++) sampleIndices.Add(i);

                var scored = new List<(Play Move, HandPlan NextPlan, double Score)>(sampleIndices.Count);
                foreach (var idx in sampleIndices.Distinct())
                {
                    token.ThrowIfCancellationRequested();
                    var m = ordered[idx];
                    var rest = RestPlan(m);
                    var wildPen = AiTactics.CountWilds(m.Cards, level) * 0.25;
                    scored.Add((m, rest, rest.Score - wildPen));
                }
                foreach (var item in scored.OrderByDescending(x => x.Score).Take(3))
                    Add(item.Move, knownRest: item.NextPlan);

                Add(ordered[0]);
                Add(ordered[^1]);
            }
        }

        // 4. 炸弹候选（覆盖至多 2 个最小可用炸弹）
        var bombs = legal.Where(play => CardRules.Tier(play) > 0)
            .OrderBy(play => CardRules.Tier(play))
            .ThenBy(play => AiTactics.CountWilds(play.Cards, level))
            .ThenBy(play => play.Power)
            .Take(2);
        foreach (var bomb in bombs) Add(bomb);

        return list;
    }

    private static Candidate? Simulate(WorldModel world, List<Candidate> candidates, AiTurn turn,
        AiParameters profile, CancellationToken token)
    {
        var budget = turn.Budget;
        var thinkMs = Math.Max(1, (int)Math.Round(budget.ThinkMilliseconds * profile.SearchTimeScale));
        var maxSamples = Math.Min(budget.MaxSamples, profile.MaxSearchSamples);
        if (maxSamples <= 0) return candidates[0];

        var threads = budget.Threads > 0 ? budget.Threads : Math.Clamp(Environment.ProcessorCount - 1, 1, 4);
        var seed = budget.Seed ?? Environment.TickCount;
        var clock = Stopwatch.StartNew();
        var count = candidates.Count;

        // 配对差分矩阵：在公共随机数（CRN）下，精确统计 diff(i, j) = v[i] - v[j] 的均值与方差
        var diffSum = new double[count, count];
        var diffSq = new double[count, count];

        var basePhase1 = thinkMs >= 600
            ? Math.Min(maxSamples / 4, profile.Phase1Samples * 2)
            : profile.Phase1Samples;
        var useMultiRound = count > profile.Phase2TopK && basePhase1 > 0 && maxSamples > basePhase1 + 12;
        var phase1Limit = useMultiRound ? Math.Min(basePhase1, maxSamples) : maxSamples;

        // 阶段一：全候选共享场景粗评（或单阶段直接跑到结束）
        var active = Enumerable.Range(0, count).ToArray();
        var done = RunPhase(world, candidates, active, turn, profile, diffSum, diffSq,
            targetSamples: phase1Limit, thinkMs: useMultiRound ? (int)(thinkMs * 0.40) : thinkMs,
            threads, seed, clock, allowEarlyStop: !useMultiRound, token);

        if (done == 0) return candidates[0];

        // 阶段二：基于配对差分 SE 安全剪枝，保留 Top-K 与统计接近的竞争者
        if (useMultiRound && done >= 24 && done < maxSamples && clock.ElapsedMilliseconds < thinkMs - 10)
        {
            active = SelectSurvivors(candidates, active, diffSum, diffSq, profile.Phase2TopK, 1.8, profile.BaselinePrior);
            if (active.Length == 1) return candidates[active[0]];

            for (var i = 0; i < count; i++) candidates[i].Active = false;
            for (var i = 0; i < active.Length; i++) candidates[active[i]].Active = true;

            var midLimit = active.Length > 3 ? Math.Min(maxSamples, done + Math.Max(36, profile.Phase1Samples * 2)) : maxSamples;
            var midThink = active.Length > 3 ? (int)(thinkMs * 0.72) : thinkMs;
            done = RunPhase(world, candidates, active, turn, profile, diffSum, diffSq,
                targetSamples: midLimit, thinkMs: midThink, threads, unchecked(seed + 1000003), clock,
                allowEarlyStop: true, token);

            // 阶段三：若仍有 >3 个候选且预算充足，再精简至 Top 3 决赛圈集中精评
            if (active.Length > 3 && done < maxSamples && clock.ElapsedMilliseconds < thinkMs - 10
                && !SettledPaired(candidates, active, diffSum, diffSq, done))
            {
                active = SelectSurvivors(candidates, active, diffSum, diffSq, 3, 1.9, profile.BaselinePrior);
                if (active.Length == 1) return candidates[active[0]];

                for (var i = 0; i < count; i++) candidates[i].Active = false;
                for (var i = 0; i < active.Length; i++) candidates[active[i]].Active = true;

                RunPhase(world, candidates, active, turn, profile, diffSum, diffSq,
                    targetSamples: maxSamples, thinkMs: thinkMs, threads, unchecked(seed + 2000003), clock,
                    allowEarlyStop: true, token);
            }
        }
        else if (useMultiRound && done < maxSamples && clock.ElapsedMilliseconds < thinkMs - 10)
        {
            RunPhase(world, candidates, active, turn, profile, diffSum, diffSq,
                targetSamples: maxSamples, thinkMs: thinkMs, threads, unchecked(seed + 1000003), clock,
                allowEarlyStop: true, token);
        }

        Candidate? best = null;
        var bestMean = double.NegativeInfinity;
        for (var i = 0; i < count; i++)
        {
            var c = candidates[i];
            if (!c.Active || c.Samples == 0) continue;
            var mean = c.Sum / c.Samples + (c.Preferred ? profile.BaselinePrior : 0);
            if (mean > bestMean) { bestMean = mean; best = c; }
        }
        return best ?? candidates[0];
    }

    private static int[] SelectSurvivors(List<Candidate> candidates, int[] active, double[,] diffSum, double[,] diffSq,
        int topK, double seMargin, double prior)
    {
        var ranked = active
            .OrderByDescending(i => candidates[i].Samples > 0
                ? candidates[i].Sum / candidates[i].Samples + (candidates[i].Preferred ? prior : 0)
                : double.NegativeInfinity)
            .ToArray();

        var keep = new List<int>(Math.Min(ranked.Length, topK + 2));
        var leader = ranked[0];
        var n = candidates[leader].Samples;

        for (var rank = 0; rank < ranked.Length; rank++)
        {
            var idx = ranked[rank];
            if (rank == 0) { keep.Add(idx); continue; }
            if (n >= 12)
            {
                var meanDiff = diffSum[leader, idx] / n;
                var varDiff = Math.Max(0, diffSq[leader, idx] / n - meanDiff * meanDiff);
                var se = Math.Sqrt(varDiff / n);
                // 若被领先者拉开超过 3.0 倍配对 SE，即使在 Top-K 内也直接淘汰（提速明显）
                if (rank >= 2 && meanDiff > 3.0 * se) continue;
                if (rank < topK || (keep.Count < topK + 2 && meanDiff <= seMargin * se))
                    keep.Add(idx);
            }
            else if (rank < topK)
            {
                keep.Add(idx);
            }
        }
        return keep.ToArray();
    }

    private static int RunPhase(WorldModel world, List<Candidate> candidates, int[] activeIndices,
        AiTurn turn, AiParameters profile, double[,] diffSum, double[,] diffSq,
        int targetSamples, int thinkMs, int threads, int seed, Stopwatch clock,
        bool allowEarlyStop, CancellationToken token)
    {
        var gate = new object();
        var sharedSamples = candidates[activeIndices[0]].Samples;
        var stop = sharedSamples >= targetSamples || clock.ElapsedMilliseconds >= thinkMs;
        if (stop) return sharedSamples;

        void Worker(int workerId)
        {
            var random = new Random(unchecked(seed + workerId * 7919));
            var values = new double[activeIndices.Length];
            var countBuf = new CardCountBuffer();
            var simProfile = profile;
            var rootSim = new DealSim(turn.Level, simProfile);
            var workSim = new DealSim(turn.Level, simProfile);
            var plans = new HandPlan?[4];

            while (!Volatile.Read(ref stop) && !token.IsCancellationRequested)
            {
                world.DealInto(random, rootSim.Hands, rootSim.Counts);
                for (var s = 0; s < 4; s++)
                {
                    plans[s] = (s != (int)turn.Seat && rootSim.Counts[s] > 0)
                        ? HandPlanner.PlanSpan(rootSim.HandSpan(s), turn.Level, HandPlanner.QuickBudget,
                            allowTwoWildFlush: false, exactWildPair: true)
                        : null;
                }
                rootSim.InitState(plans, world.PlayedNatural, world.PlayedWilds,
                    turn.Seat, turn.Target, turn.PreviousPlayer, turn.Passes, world.Finished);

                for (var a = 0; a < activeIndices.Length && !token.IsCancellationRequested; a++)
                {
                    var cand = candidates[activeIndices[a]];
                    workSim.ResetFrom(rootSim);
                    workSim.Play(cand.Move, cand.Rest);
                    values[a] = world.Outcome(workSim.Run(countBuf, random));
                }
                if (token.IsCancellationRequested) break;

                lock (gate)
                {
                    if (stop) break;
                    for (var a = 0; a < activeIndices.Length; a++)
                    {
                        var ci = activeIndices[a];
                        var v = values[a];
                        candidates[ci].Sum += v;
                        candidates[ci].SumSquares += v * v;
                        candidates[ci].Samples++;
                    }
                    // 更新活跃候选两两配对差分统计（CRN 方差显著小于独立方差）
                    for (var a = 0; a < activeIndices.Length; a++)
                    {
                        var ci = activeIndices[a];
                        var va = values[a];
                        for (var b = a + 1; b < activeIndices.Length; b++)
                        {
                            var cj = activeIndices[b];
                            var d = va - values[b];
                            diffSum[ci, cj] += d;
                            diffSum[cj, ci] -= d;
                            var d2 = d * d;
                            diffSq[ci, cj] += d2;
                            diffSq[cj, ci] += d2;
                        }
                    }
                    sharedSamples++;
                    if (sharedSamples >= targetSamples
                        || clock.ElapsedMilliseconds >= thinkMs
                        || (allowEarlyStop && SettledPaired(candidates, activeIndices, diffSum, diffSq, sharedSamples)))
                    {
                        stop = true;
                    }
                }
            }
        }

        if (threads <= 1)
            Worker(0);
        else
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, Worker);

        token.ThrowIfCancellationRequested();
        return sharedSamples;
    }

    /// <summary>基于 CRN 配对差分标准误的早停判定：领先者对所有其余候选都超出 3.2 倍配对标准误即提前结束。</summary>
    private static bool SettledPaired(List<Candidate> candidates, int[] active,
        double[,] diffSum, double[,] diffSq, int samples)
    {
        if (samples < 56 || active.Length <= 1) return false;
        var best = active[0];
        var bestMean = candidates[best].Sum / samples;
        for (var i = 1; i < active.Length; i++)
        {
            var idx = active[i];
            var mean = candidates[idx].Sum / samples;
            if (mean > bestMean) { bestMean = mean; best = idx; }
        }

        for (var i = 0; i < active.Length; i++)
        {
            var other = active[i];
            if (other == best) continue;
            var meanDiff = diffSum[best, other] / samples;
            if (meanDiff <= 0) return false;
            var varDiff = Math.Max(0, diffSq[best, other] / samples - meanDiff * meanDiff);
            var se = Math.Sqrt(varDiff / samples);
            if (meanDiff <= 3.2 * se) return false;
        }
        return true;
    }

    /// <summary>
    /// 牌桌世界模型（只使用自己手牌 + 公开信息）：
    /// 1) 精确未见牌池与全局已出牌统计；
    /// 2) 贡还牌硬锁定（knownCards）与进贡上限硬约束（进贡者原手牌不可能有严格大于贡牌的非配牌）；
    /// 3) 基于出牌历史的 PASS 推理与风格画像软权重，用于加权无放回抽样对手手牌。
    /// </summary>
    private sealed class WorldModel
    {
        private readonly AiTurn _turn;
        private readonly Card[] _pool;
        private readonly List<Card>[] _known;
        private readonly double[,] _weights;     // [seat, poolIndex]；0 表示硬约束禁止持有
        private readonly int[] _seatOrder;       // 按约束最紧到最松排序的其他 3 个座位
        private readonly bool _useWeighted;
        public readonly int[] PlayedNatural;     // 索引 2..16，全局已出自然牌张数
        public readonly int PlayedWilds;         // 全局已出红桃级牌张数
        public IReadOnlyList<Seat> Finished { get; }

        private WorldModel(AiTurn turn, Card[] pool, List<Card>[] known, double[,] weights,
            int[] seatOrder, bool useWeighted, int[] playedNatural, int playedWilds, IReadOnlyList<Seat> finished)
        {
            _turn = turn;
            _pool = pool;
            _known = known;
            _weights = weights;
            _seatOrder = seatOrder;
            _useWeighted = useWeighted;
            PlayedNatural = playedNatural;
            PlayedWilds = playedWilds;
            Finished = finished;
        }

        public static WorldModel? Create(AiTurn turn, AiParameters profile)
        {
            var own = new HashSet<int>(turn.Hand.Length);
            for (var i = 0; i < turn.Hand.Length; i++) own.Add(turn.Hand[i].Id);

            var played = new HashSet<int>();
            var playedNatural = new int[17];
            var playedWilds = 0;
            for (var i = 0; i < turn.History.Count; i++)
            {
                if (turn.History[i].Play is not { } play) continue;
                for (var j = 0; j < play.Cards.Length; j++)
                {
                    var card = play.Cards[j];
                    if (!played.Add(card.Id)) continue;
                    if (card.IsWild(turn.Level)) playedWilds++;
                    else playedNatural[card.Rank]++;
                }
            }

            var unseen = new List<Card>(108 - own.Count - played.Count);
            var fullDeck = CardRules.FullDeck();
            for (var i = 0; i < fullDeck.Length; i++)
            {
                var c = fullDeck[i];
                if (!own.Contains(c.Id) && !played.Contains(c.Id)) unseen.Add(c);
            }

            var others = new List<Seat>(3);
            var othersSum = 0;
            foreach (var seat in Table.Seats)
            {
                if (seat == turn.Seat) continue;
                others.Add(seat);
                othersSum += turn.Remaining[(int)seat];
            }
            if (turn.Remaining[(int)turn.Seat] != turn.Hand.Length || othersSum != unseen.Count) return null;

            // 1) 贡还牌硬锁定：收贡者持贡牌、进贡者持还牌（若尚未打出）
            var known = new List<Card>[4];
            for (var i = 0; i < 4; i++) known[i] = [];
            var freeIds = new HashSet<int>(unseen.Count);
            for (var i = 0; i < unseen.Count; i++) freeIds.Add(unseen[i].Id);

            foreach (var exchange in turn.Exchanges)
            {
                if (exchange.Receiver != turn.Seat && freeIds.Remove(exchange.Gift.Id))
                    known[(int)exchange.Receiver].Add(exchange.Gift);
                if (exchange.Returned is { } returned && exchange.Giver != turn.Seat && freeIds.Remove(returned.Id))
                    known[(int)exchange.Giver].Add(returned);
            }
            var conflict = false;
            for (var i = 0; i < others.Count; i++)
                if (known[(int)others[i]].Count > turn.Remaining[(int)others[i]]) { conflict = true; break; }
            if (conflict)
            {
                for (var i = 0; i < 4; i++) known[i].Clear();
                freeIds.Clear();
                for (var i = 0; i < unseen.Count; i++) freeIds.Add(unseen[i].Id);
            }

            var pool = new List<Card>(freeIds.Count);
            for (var i = 0; i < unseen.Count; i++)
                if (freeIds.Contains(unseen[i].Id)) pool.Add(unseen[i]);
            var poolArray = pool.ToArray();

            // 2) 构建每家对每张未知牌的先验权重（含进贡上限硬约束 + 历史 PASS/风格软推理）
            var weights = new double[4, poolArray.Length];
            for (var s = 0; s < 4; s++)
                for (var p = 0; p < poolArray.Length; p++)
                    weights[s, p] = 1.0;

            var useWeighted = false;
            var forbidCounts = new int[4];

            if (profile.UseHistoryInference && poolArray.Length > 0)
            {
                // 2a) 进贡上限硬约束：按规则，进贡者交出的必是其原手牌中最大的非红桃级牌，
                // 因此其未公开的其余手牌里绝不可能存在严格大于贡牌的非红桃级牌。
                foreach (var exchange in turn.Exchanges)
                {
                    if (exchange.Giver == turn.Seat) continue;
                    var giver = (int)exchange.Giver;
                    var maxPower = CardRules.Power(exchange.Gift.Rank, turn.Level);
                    for (var p = 0; p < poolArray.Length; p++)
                    {
                        var c = poolArray[p];
                        if (!c.IsWild(turn.Level) && CardRules.Power(c.Rank, turn.Level) > maxPower)
                        {
                            if (weights[giver, p] > 0)
                            {
                                weights[giver, p] = 0.0;
                                forbidCounts[giver]++;
                                useWeighted = true;
                            }
                        }
                    }
                }

                // 2b) 顺时重放本副公开历史，推导 PASS 约束与风格软权重
                if (turn.History.Count > 0 && profile.InferenceStrength > 0)
                {
                    ApplyHistoryInference(turn, poolArray, weights, profile.InferenceStrength, ref useWeighted);
                }
            }

            // 按硬约束数量降序、所需补牌数升序排列补牌顺序（最受限座位先抽，减少冲突）
            var seatOrder = others
                .OrderByDescending(s => forbidCounts[(int)s])
                .ThenBy(s => turn.Remaining[(int)s] - known[(int)s].Count)
                .Select(s => (int)s)
                .ToArray();

            var finished = turn.Finished.Count == turn.Remaining.Count(count => count == 0)
                ? turn.Finished
                : Table.Seats.Where(seat => turn.Remaining[(int)seat] == 0).ToArray();

            return new WorldModel(turn, poolArray, known, weights, seatOrder, useWeighted, playedNatural, playedWilds, finished);
        }

        private static void ApplyHistoryInference(AiTurn turn, Card[] pool, double[,] weights,
            double strength, ref bool useWeighted)
        {
            var level = turn.Level;
            var rem = new int[4] { 27, 27, 27, 27 };
            var finishedCount = 0;
            Play? trickTarget = null;
            Seat? trickLeader = null;
            var trickPasses = 0;

            var totalPlays = new int[4];
            var passCounts = new int[4];
            var bigLeads = new int[4];
            var bombPlays = new int[4];

            // 池中各点数张数（用于识别仍可组炸弹的点数）
            var poolRankCounts = new int[17];
            for (var p = 0; p < pool.Length; p++)
                if (!pool[p].IsWild(level)) poolRankCounts[pool[p].Rank]++;

            double Blend(double factor) => 1.0 - strength * (1.0 - factor);

            for (var h = 0; h < turn.History.Count; h++)
            {
                var rec = turn.History[h];
                var seat = (int)rec.Seat;
                if (rec.Play is { } play)
                {
                    var isLead = trickTarget is null;
                    totalPlays[seat]++;
                    if (isLead && play.Power >= 14 && CardRules.Tier(play) == 0) bigLeads[seat]++;
                    if (CardRules.Tier(play) > 0) bombPlays[seat]++;

                    rem[seat] = Math.Max(0, rem[seat] - play.Cards.Length);
                    if (rem[seat] == 0) finishedCount++;
                    trickTarget = play;
                    trickLeader = rec.Seat;
                    trickPasses = 0;
                }
                else
                {
                    passCounts[seat]++;
                    // 仅对敌方高点出牌或残局紧急出牌选择 PASS 时推导弱牌信号（低点过牌多因不拆牌型，不能误判为无大牌）
                    if (trickTarget is not null && trickLeader is { } leader
                        && rec.Seat != turn.Seat && Table.Team(rec.Seat) != Table.Team(leader))
                    {
                        var leaderRem = rem[(int)leader];
                        var urgent = leaderRem <= 4;
                        var tPower = trickTarget.Power;
                        var tKind = trickTarget.Kind;

                        if (tKind == Kind.Single && (tPower >= 13 || urgent))
                        {
                            var singleFactor = Blend(urgent ? 0.28 : (tPower >= 15 ? 0.45 : 0.68));
                            var jokerFactor = Blend(urgent ? 0.22 : (tPower >= 15 ? 0.35 : 0.65));
                            for (var p = 0; p < pool.Length; p++)
                            {
                                if (weights[seat, p] <= 0) continue;
                                var c = pool[p];
                                var cp = CardRules.Power(c.Rank, level);
                                if (cp <= tPower) continue;
                                weights[seat, p] *= c.IsJoker ? jokerFactor : singleFactor;
                                useWeighted = true;
                            }
                        }
                        else if (tKind == Kind.Pair && (tPower >= 13 || urgent))
                        {
                            var pairFactor = Blend(urgent ? 0.45 : 0.78);
                            for (var p = 0; p < pool.Length; p++)
                            {
                                if (weights[seat, p] <= 0) continue;
                                var cp = CardRules.Power(pool[p].Rank, level);
                                if (cp > tPower) { weights[seat, p] *= pairFactor; useWeighted = true; }
                            }
                        }

                        // 面对残牌极危敌方依然 PASS → 显著降低该座持有炸弹与王牌的后验权重
                        if (urgent)
                        {
                            var bombFactor = Blend(0.38);
                            for (var p = 0; p < pool.Length; p++)
                            {
                                if (weights[seat, p] <= 0) continue;
                                var c = pool[p];
                                if (c.IsJoker || c.IsWild(level) || poolRankCounts[c.Rank] >= 4)
                                {
                                    weights[seat, p] *= bombFactor;
                                    useWeighted = true;
                                }
                            }
                        }
                    }

                    // 跟踪换圈
                    if (trickLeader is { } lastSeat)
                    {
                        var lastActive = rem[(int)lastSeat] > 0 ? 1 : 0;
                        var required = 4 - finishedCount - lastActive;
                        if (++trickPasses >= required)
                        {
                            trickTarget = null;
                            trickLeader = null;
                            trickPasses = 0;
                        }
                    }
                }
            }

            // 风格软偏置（参考 guandan-assistant opponentModel 的统计口径，温和微调防过拟合）
            for (var s = 0; s < 4; s++)
            {
                if (s == (int)turn.Seat || rem[s] == 0) continue;
                var denom = totalPlays[s] + passCounts[s];
                if (denom < 4) continue;
                var passRate = (double)passCounts[s] / denom;
                var bigLeadRate = totalPlays[s] > 0 ? (double)bigLeads[s] / totalPlays[s] : 0;

                var bigCardMult = 1.0;
                if (passRate > 0.45) bigCardMult *= 1.0 + 0.16 * strength;      // 保守者更可能留大牌
                if (bigLeadRate > 0.30) bigCardMult *= 1.0 - 0.14 * strength;   // 激进大牌领出者大牌已耗较多
                var bombRankMult = bombPlays[s] > 0 ? 1.0 + 0.15 * strength : 1.0;

                if (Math.Abs(bigCardMult - 1.0) > 1e-3 || Math.Abs(bombRankMult - 1.0) > 1e-3)
                {
                    for (var p = 0; p < pool.Length; p++)
                    {
                        if (weights[s, p] <= 0) continue;
                        var c = pool[p];
                        if (CardRules.Power(c.Rank, level) >= 14) weights[s, p] *= bigCardMult;
                        if (!c.IsWild(level) && poolRankCounts[c.Rank] >= 4) weights[s, p] *= bombRankMult;
                        useWeighted = true;
                    }
                }
            }

            // 防止极小下溢：保留非零权重的合理下限（硬约束 0 保持为 0）
            for (var s = 0; s < 4; s++)
                for (var p = 0; p < pool.Length; p++)
                    if (weights[s, p] > 0 && weights[s, p] < 0.04) weights[s, p] = 0.04;
        }

        /// <summary>直接把抽样手牌写入平铺的 4×27 缓冲区，推演过程零堆分配。</summary>
        public void DealInto(Random random, Card[] flatHands, int[] counts)
        {
            var mySeat = (int)_turn.Seat;
            var myOffset = mySeat * 27;
            var myHand = _turn.Hand;
            for (var i = 0; i < myHand.Length; i++) flatHands[myOffset + i] = myHand[i];
            counts[mySeat] = myHand.Length;

            var poolLen = _pool.Length;
            Span<int> avail = poolLen <= 128 ? stackalloc int[poolLen] : new int[poolLen];
            for (var i = 0; i < poolLen; i++) avail[i] = i;
            var availCount = poolLen;

            if (!_useWeighted)
            {
                // 部分 Fisher-Yates 洗牌：零克隆、零分配
                for (var sIdx = 0; sIdx < _seatOrder.Length; sIdx++)
                {
                    var seat = _seatOrder[sIdx];
                    var offset = seat * 27;
                    var pos = 0;
                    var known = _known[seat];
                    for (var i = 0; i < known.Count; i++) flatHands[offset + pos++] = known[i];
                    var targetCount = _turn.Remaining[seat];
                    var need = targetCount - pos;
                    if (sIdx == _seatOrder.Length - 1)
                    {
                        for (var k = 0; k < availCount && pos < targetCount; k++)
                            flatHands[offset + pos++] = _pool[avail[k]];
                    }
                    else
                    {
                        for (var k = 0; k < need && availCount > 0; k++)
                        {
                            var pickPos = random.Next(availCount);
                            flatHands[offset + pos++] = _pool[avail[pickPos]];
                            avail[pickPos] = avail[--availCount];
                        }
                    }
                    counts[seat] = pos;
                }
                return;
            }

            // 带硬/软约束的高效无放回加权抽样（零堆分配）
            for (var sIdx = 0; sIdx < _seatOrder.Length; sIdx++)
            {
                var seat = _seatOrder[sIdx];
                var offset = seat * 27;
                var pos = 0;
                var known = _known[seat];
                for (var i = 0; i < known.Count; i++) flatHands[offset + pos++] = known[i];
                var targetCount = _turn.Remaining[seat];
                var need = targetCount - pos;

                if (sIdx == _seatOrder.Length - 1)
                {
                    for (var k = 0; k < availCount && pos < targetCount; k++)
                        flatHands[offset + pos++] = _pool[avail[k]];
                    counts[seat] = pos;
                    continue;
                }

                for (var k = 0; k < need && availCount > 0; k++)
                {
                    double totalWeight = 0;
                    for (var j = 0; j < availCount; j++)
                        totalWeight += _weights[seat, avail[j]];

                    int pickPos;
                    if (totalWeight <= 0)
                    {
                        pickPos = random.Next(availCount);
                    }
                    else
                    {
                        var r = random.NextDouble() * totalWeight;
                        pickPos = availCount - 1;
                        for (var j = 0; j < availCount; j++)
                        {
                            r -= _weights[seat, avail[j]];
                            if (r <= 0) { pickPos = j; break; }
                        }
                    }

                    flatHands[offset + pos++] = _pool[avail[pickPos]];
                    avail[pickPos] = avail[--availCount];
                }
                counts[seat] = pos;
            }
        }

        /// <summary>本副结果对本队的价值：升级数、双上贡牌优势，以及能否直接过 A 或阻止对手过 A。</summary>
        public double Outcome(IReadOnlyList<Seat> order)
        {
            var first = order[0];
            var team = Table.Team(first);
            var partnerIdx = IndexOf(order, Table.Partner(first));
            var steps = order.Count - partnerIdx;
            var before = _turn.Levels[team];
            var after = Math.Min(14, before + steps);
            var overA = _turn.LevelTeam == team && _turn.Level == 14 && steps >= 2;

            double value;
            if (overA)
            {
                value = 12.0;
            }
            else
            {
                var levelGain = after - before;
                var reachABonus = before < 14 && after == 14 ? 0.35 : 0.0;
                var sweepBonus = steps == 3 ? 0.45 : 0.0; // 双上附带双贡与强烈下副优势
                value = 1.0 + levelGain + 0.35 * steps + reachABonus + sweepBonus;
            }
            return team == Table.Team(_turn.Seat) ? value : -value;
        }

        private static int IndexOf(IReadOnlyList<Seat> order, Seat seat)
        {
            for (var i = 0; i < order.Count; i++) if (order[i] == seat) return i;
            return order.Count - 1;
        }
    }
}

/// <summary>与 MatchSession 规则完全一致的零堆分配高速推演器（平铺 4×27 数组 + O(1) 交换扣牌 + 可复用实例）。</summary>
internal sealed class DealSim(int level, AiParameters profile)
{
    public readonly Card[] Hands = new Card[4 * 27];
    public readonly int[] Counts = new int[4];
    private readonly HandPlan?[] _plans = new HandPlan?[4];
    private readonly int[] _playedNatural = new int[17];
    private readonly Seat[] _finished = new Seat[4];
    private readonly Seat[] _orderBuf = new Seat[4];
    private int _playedWilds;
    private int _finishedCount;
    private Seat _current;
    private Play? _target;
    private Seat? _last;
    private int _passes;
    private bool _over;

    public ReadOnlySpan<Card> HandSpan(int seatIdx) => Hands.AsSpan(seatIdx * 27, Counts[seatIdx]);

    public void InitState(HandPlan?[] plans, int[] playedNatural, int playedWilds,
        Seat current, Play? target, Seat? last, int passes, IReadOnlyList<Seat> finished)
    {
        for (var i = 0; i < 4; i++) _plans[i] = plans[i];
        Array.Copy(playedNatural, _playedNatural, 17);
        _playedWilds = playedWilds;
        _finishedCount = finished.Count;
        for (var i = 0; i < _finishedCount; i++) _finished[i] = finished[i];
        _current = current;
        _target = target;
        _last = last;
        _passes = passes;
        _over = false;
    }

    public void ResetFrom(DealSim src)
    {
        Array.Copy(src.Hands, Hands, 4 * 27);
        Counts[0] = src.Counts[0]; Counts[1] = src.Counts[1]; Counts[2] = src.Counts[2]; Counts[3] = src.Counts[3];
        _plans[0] = src._plans[0]; _plans[1] = src._plans[1]; _plans[2] = src._plans[2]; _plans[3] = src._plans[3];
        Array.Copy(src._playedNatural, _playedNatural, 17);
        _playedWilds = src._playedWilds;
        _finishedCount = src._finishedCount;
        for (var i = 0; i < _finishedCount; i++) _finished[i] = src._finished[i];
        _current = src._current;
        _target = src._target;
        _last = src._last;
        _passes = src._passes;
        _over = src._over;
    }

    /// <summary>当前座位打出指定牌（null 为过牌），并使用调用方给出的剩余拆牌方案。</summary>
    public void Play(Play? move, HandPlan rest)
    {
        _plans[(int)_current] = rest;
        Apply(move);
    }

    public Seat[] Run(CardCountBuffer countBuf, Random random, int maxSteps = 900)
    {
        var useCount = profile.UsePlayoutCardCount;
        var epsilon = profile.PlayoutEpsilon;

        for (var step = 0; step < maxSteps && !_over; step++)
        {
            var seat = _current;
            var seatIdx = (int)seat;
            var handCount = Counts[seatIdx];
            var handSpan = Hands.AsSpan(seatIdx * 27, handCount);
            var plan = _plans[seatIdx];

            if (plan is null || plan.Groups.Count == 0)
            {
                plan = _plans[seatIdx] = HandPlanner.PlanSpan(handSpan, level, HandPlanner.QuickBudget,
                    allowTwoWildFlush: false, exactWildPair: true);
            }

            // 仅在残局阶段（自己 ≤12 张或任意对手 ≤6 张）启用快速记牌
            CardCountView? counts = null;
            if (useCount)
            {
                var r1 = Counts[(seatIdx + 1) & 3];
                var r3 = Counts[(seatIdx + 3) & 3];
                var enemyMin = Math.Min(r1 == 0 ? 99 : r1, r3 == 0 ? 99 : r3);
                if (handCount <= 12 || enemyMin <= 6)
                    counts = CardCountView.FromPlayedFast(handSpan, _playedNatural, _playedWilds, level, countBuf);
            }

            var firstFinisher = _finishedCount > 0 ? _finished[0] : (Seat?)null;
            var view = new TableView(seat, level, _target, _last, Counts, _passes, firstFinisher, _finishedCount, counts);

            var move = AiTactics.DecideFast(handSpan, plan, view, profile);

            if (epsilon > 0 && _target is null && plan.Turns >= 3 && random.NextDouble() < epsilon)
            {
                var groups = plan.Groups;
                for (var g = 0; g < groups.Count; g++)
                {
                    var alt = groups[g];
                    if (CardRules.Tier(alt) == 0 && !ReferenceEquals(alt, move) && view.EvalStrength(alt) < 0.55)
                    {
                        move = alt;
                        break;
                    }
                }
            }

            if (move is null && _target is null) move = AiTactics.Single(handSpan[0], level);

            if (move is null)
            {
                _plans[seatIdx] = plan;
            }
            else if (ContainsGroup(plan.Groups, move))
            {
                _plans[seatIdx] = plan.Without(move);
            }
            else
            {
                _plans[seatIdx] = null;
            }
            Apply(move);
        }

        var pos = 0;
        for (var i = 0; i < _finishedCount && pos < 4; i++) _orderBuf[pos++] = _finished[i];
        for (var s = 0; s < 4 && pos < 4; s++)
        {
            var seat = (Seat)s;
            var already = false;
            for (var i = 0; i < _finishedCount; i++)
                if (_finished[i] == seat) { already = true; break; }
            if (!already) _orderBuf[pos++] = seat;
        }
        return _orderBuf;
    }

    private static bool ContainsGroup(IReadOnlyList<Play> groups, Play move)
    {
        for (var i = 0; i < groups.Count; i++)
            if (ReferenceEquals(groups[i], move)) return true;
        return false;
    }

    private void Apply(Play? move)
    {
        var seat = _current;
        var seatIdx = (int)seat;
        if (move is not null)
        {
            var offset = seatIdx * 27;
            var count = Counts[seatIdx];
            var cards = move.Cards;
            for (var i = 0; i < cards.Length; i++)
            {
                var c = cards[i];
                var id = c.Id;
                for (var j = 0; j < count; j++)
                {
                    if (Hands[offset + j].Id == id)
                    {
                        Hands[offset + j] = Hands[offset + --count];
                        break;
                    }
                }
                if (c.IsWild(level)) _playedWilds++;
                else _playedNatural[c.Rank]++;
            }
            Counts[seatIdx] = count;
            _target = move;
            _last = seat;
            _passes = 0;
            if (count == 0)
            {
                _finished[_finishedCount++] = seat;
                if ((_finishedCount == 2 && Table.Team(_finished[0]) == Table.Team(_finished[1])) || _finishedCount == 3)
                {
                    _over = true;
                    return;
                }
            }
            _current = NextActive(seat);
            return;
        }

        if (_last is not { } last) { _current = NextActive(seat); return; }
        var lastActive = Counts[(int)last] != 0;
        var required = 4 - _finishedCount - (lastActive ? 1 : 0);
        if (++_passes < required)
        {
            _current = NextActive(seat);
            return;
        }
        var partner = Table.Partner(last);
        _current = lastActive ? last : Counts[(int)partner] != 0 ? partner : NextActive(last);
        _target = null;
        _last = null;
        _passes = 0;
    }

    private Seat NextActive(Seat after)
    {
        var next = after;
        for (var i = 0; i < 4; i++)
        {
            next = Table.Next(next);
            if (Counts[(int)next] != 0) return next;
        }
        return next;
    }
}

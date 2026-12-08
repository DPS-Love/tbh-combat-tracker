using System;
using System.Collections.Generic;

namespace TbhCombatTracker
{
    /// <summary>
    /// 从战斗事件算出统计：分段、归因、分桶全在这里。
    ///
    /// **实时统计和导入日志走的是同一个解析器**：游戏里 hook 产出的事件一边写进日志文件、
    /// 一边喂给这里；导入时从文件读出同样的事件再喂一遍。所以两边的数字必然一致，
    /// 以后给解析器加了新维度，旧日志导入时也能算出来——这是按事件记日志、而不是按结果记日志的全部意义。
    ///
    /// 纯 C#：不碰 Unity 和游戏类型，时间只用事件自带的时间戳。
    /// </summary>
    public sealed class CombatParser
    {
        public sealed class Options
        {
            /// <summary>按关卡信号分段；关掉则按 <see cref="IdleSeconds"/> 的空闲时间分段。</summary>
            public bool SegmentByStage = true;
            public float IdleSeconds = 8f;
            /// <summary>
            /// 最多给几段已结束的战斗留着详细数据，0 = 不限。超出的只卸载详细数据，
            /// 摘要仍在 <see cref="Session.Records"/> 里。只给实时会话用，导入的日志全部保留。
            /// </summary>
            public int MaxEncounters;
        }

        /// <summary>切段后的静默期，防止两个关卡信号同时触发切出一个空段。</summary>
        public const double DebounceSeconds = 1.5;

        /// <summary>
        /// 开始信号切段之后这么久之内到达的关卡名变化，视为同一次换关：给刚切的段改名，
        /// 而不是再切一段。游戏是先翻标志、后刷新关卡名文本还是相反，两种顺序都见过，不能押一边。
        /// </summary>
        public const double RelabelWindowSeconds = 4.0;

        /// <summary>每秒一个桶，一段最多记这么久，防止一段永远不结束时无限增长。</summary>
        private const int MaxBucketSeconds = 6 * 3600;

        public Session Session { get; }
        public Options Opt { get; }

        /// <summary>新的一段开始（已经知道标题）。实时会话用它打日志。</summary>
        public Action<Encounter> Started;
        /// <summary>刚开始的那段被更正了标题。</summary>
        public Action<Encounter> Relabeled;
        /// <summary>一段结束、收进 <see cref="Session.Records"/>。</summary>
        public Action<Encounter> Closed;

        private int _encounterCounter = 1;

        // ---- 关卡分段的状态 ----
        private string _lastStageName;
        private bool _hasStageStart;
        private bool _lastStageStart;
        private double _lastSegmentAt = double.NegativeInfinity;
        private bool _lastCutByFlag;
        private string _segName;
        private int _segRun;
        private int _stageCount;

        public CombatParser(Session session, Options options)
        {
            Session = session ?? throw new ArgumentNullException(nameof(session));
            Opt = options ?? new Options();
            if (Session.Current == null)
                Session.Current = new Encounter { Index = _encounterCounter };
        }

        public void Apply(in CombatEvent e)
        {
            Session.EventCount++;
            switch (e.Kind)
            {
                case EventKind.Unit:
                    DefineUnit(e);
                    break;

                case EventKind.Ability:
                    Session.Abilities[e.A] = new AbilityInfo { Id = e.A, Key = e.Key, Name = e.Text };
                    break;

                case EventKind.Damage:
                    // 对手是被打的怪物（B）
                    Add(TrackerView.Outgoing, e.A, e.T, e.Amount, e.Crit, e.DamageType, e.Attribute,
                        SkillName(e.Ability), -1, CounterpartKey(e.B));
                    break;

                case EventKind.Taken:
                    // 承伤按挨打的英雄归因（A），对手是攻击者（B）
                    Add(TrackerView.Incoming, e.A, e.T, e.Amount, e.Crit, e.DamageType, e.Attribute,
                        SkillName(e.Ability), -1, CounterpartKey(e.B));
                    break;

                case EventKind.Heal:
                    // 技能治疗归施法者（B），自愈类（B = 0）归被恢复的英雄自己（A）；对手是被恢复的英雄
                    Add(TrackerView.Healing, e.B != 0 ? e.B : e.A, e.T, e.Amount, -1, -1, -1, null, e.HealKind,
                        CounterpartKey(e.A));
                    break;

                case EventKind.StageName:
                    OnStageName(e.T, e.Text);
                    break;

                case EventKind.StageStart:
                    OnStageStart(e.T, e.Flag);
                    break;

                case EventKind.Wave:
                    break;   // 波次状态只进日志，目前不参与统计

                case EventKind.Reset:
                    Roll(e.T);
                    break;

                case EventKind.Config:
                    ApplyConfig(e.Key, e.Text);
                    break;
            }
        }

        /// <summary>设置名，写日志的一方和这里共用。</summary>
        public const string ConfigSegmentByStage = "segmentByStage";
        public const string ConfigIdleSeconds = "idleSeconds";

        /// <summary>日志里记下的设置盖过调用方给的默认值：重新解析时按当时的设置切段。不认识的设置名忽略。</summary>
        private void ApplyConfig(string key, string value)
        {
            switch (key)
            {
                case ConfigSegmentByStage:
                    Opt.SegmentByStage = value == "1";
                    break;
                case ConfigIdleSeconds:
                    if (float.TryParse(value, System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.InvariantCulture, out var idle))
                        Opt.IdleSeconds = idle;
                    break;
            }
        }

        /// <summary>导入的日志读完了：进行中的那段也收进列表。</summary>
        public void Finish()
        {
            var c = Session.Current;
            if (c != null && !c.IsEmpty)
            {
                Session.Records.Add(EncounterRecord.Of(c));
                UnloadOld();
                Closed?.Invoke(c);
            }
            Session.Current = null;
        }

        // ------------------------------------------------------------------ 统计

        private string SkillName(int aid)
        {
            if (aid <= 0) return null;
            if (Session.Abilities.TryGetValue(aid, out var a))
                return !string.IsNullOrEmpty(a.Name) ? a.Name : (a.Key ?? "");
            return "#" + aid;
        }

        /// <summary>对手分组键的前缀：怪物按种类（稳定键），其它单位按显示名。界面按前缀决定怎么显示。</summary>
        public const string CounterpartMonster = "M:", CounterpartUnit = "U:";

        private readonly Dictionary<int, string> _counterpartKeys = new Dictionary<int, string>();

        /// <summary>
        /// 对手的分组键。怪物用稳定键（<c>M:Monster_30043</c>）：同一种怪不管刷了多少只都归成一行，
        /// 界面再拿它去查游戏里的怪物译名；英雄和其它单位用显示名（<c>U:游侠</c>）。
        /// 没有具体单位（环境伤害、攻击者已消失）是空串。
        /// </summary>
        public string CounterpartKey(int id)
        {
            if (id == 0) return "";
            if (_counterpartKeys.TryGetValue(id, out var key)) return key;
            key = Session.Units.TryGetValue(id, out var u)
                ? (u.Kind == 'M' ? CounterpartMonster + (u.Key ?? u.Name) : CounterpartUnit + (u.Name ?? u.Key))
                : CounterpartUnit + "#" + id;
            // 怪物一波一波地刷，id 越攒越多；满了清掉重算，便宜
            if (_counterpartKeys.Count > 20000) _counterpartKeys.Clear();
            _counterpartKeys[id] = key;
            return key;
        }

        private void Add(TrackerView view, int id, double t, float amount, int crit, int type, int attr,
                         string skill, int healKind, string counterpart)
        {
            // 0 和 NaN 一律丢弃——它们会把 DPS 和暴击率算歪
            if (float.IsNaN(amount) || float.IsInfinity(amount) || amount <= 0f) return;

            TouchIdle(t);

            var enc = Session.Current;
            var bucket = enc.Bucket(view);
            if (!bucket.TryGetValue(id, out var s))
            {
                s = new SourceStats { InstanceId = id };
                if (Session.Units.TryGetValue(id, out var u))
                {
                    s.Name = u.Name;
                    s.ClassType = u.ClassType;
                }
                bucket[id] = s;
            }

            s.Total += amount;
            s.Hits++;
            if (amount > s.MaxHit) s.MaxHit = amount;
            if (s.FirstHitTime < 0d) s.FirstHitTime = t;
            s.LastHitTime = t;

            var sec = (int)Math.Floor(t - enc.StartTime);
            if (sec < 0) sec = 0;
            else if (sec > MaxBucketSeconds) sec = MaxBucketSeconds;
            while (s.PerSecond.Count <= sec) s.PerSecond.Add(0f);
            s.PerSecond[sec] += amount;

            if (skill != null) s.AddSkill(skill, amount, crit == 1);
            if (counterpart != null) s.AddTarget(counterpart, amount, crit == 1);

            if (view == TrackerView.Healing)
            {
                if (healKind >= 0 && healKind < s.ByHealKind.Length) s.ByHealKind[healKind] += amount;
            }
            else if (crit >= 0)
            {
                // 有分类上下文（暴击 / 元素 / 伤害类型）才统计这几项
                if (crit == 1) s.Crits++;

                if (attr >= 0 && attr < s.ByAttribute.Length) s.ByAttribute[attr] += amount;

                // EDamageType 是位标志（Melee=1, Projectile=2, AOE=4, Summon=8, DOT=16, Trap=32），
                // 一次伤害理论上只带一个位，但按位拆开更保险
                if (type == 0)
                {
                    s.ByType[0] += amount;
                }
                else if (type > 0)
                {
                    for (var bit = 0; bit < 7; bit++)
                        if ((type & (1 << bit)) != 0) s.ByType[bit + 1] += amount;
                }
            }

            enc.LastActivityTime = t;
        }

        private void DefineUnit(in CombatEvent e)
        {
            var u = new UnitInfo
            {
                Id = e.A,
                Kind = e.UnitKind,
                ClassType = e.ClassType,
                Key = e.Key,
                Name = !string.IsNullOrEmpty(e.Text) ? e.Text : e.Key,
            };
            Session.Units[u.Id] = u;
            _counterpartKeys.Remove(u.Id);   // 名字 / 种类可能变了，下次用到时重算

            // 首次记录时名字 / 职业可能还没解析出来，后面补上
            var c = Session.Current;
            if (c == null) return;
            Patch(c.Outgoing, u);
            Patch(c.Incoming, u);
            Patch(c.Healing, u);
        }

        private static void Patch(Dictionary<int, SourceStats> bucket, UnitInfo u)
        {
            if (!bucket.TryGetValue(u.Id, out var s)) return;
            if (s.Name == null) s.Name = u.Name;
            if (s.ClassType == 0) s.ClassType = u.ClassType;
        }

        // ------------------------------------------------------------------ 分段

        /// <summary>
        /// 空闲分段（关卡分段关掉时）：一段有数据后，隔 <see cref="Options.IdleSeconds"/> 秒没有新数据就另起一段。
        /// 按关卡分段时不用它，否则关卡内的间歇会被误切。
        /// </summary>
        private void TouchIdle(double t)
        {
            if (Opt.SegmentByStage) return;
            var idle = Opt.IdleSeconds;
            if (idle <= 0f) return;

            var c = Session.Current;
            if (c.IsEmpty)
            {
                c.StartTime = t;
                return;
            }

            if (t - c.LastActivityTime >= idle) Roll(t);
        }

        // 游戏初始化时会短暂显示 "Stage {0}-{1}"。采集新日志和读取旧日志共用这项判断。
        internal static bool IsResolvedStageName(string name) => !string.IsNullOrEmpty(name)
            && name.IndexOf("{0}", StringComparison.Ordinal) < 0
            && name.IndexOf("{1}", StringComparison.Ordinal) < 0;

        /// <summary>
        /// 关卡名变了就是换关卡。
        ///
        /// 【踩过的坑】最早用波次状态 <c>EStageState</c> 进入 MONSTERSPAWN 当分段点，结果每波刷怪都切一次——
        /// 那个状态机描述的是关卡内的波次循环，不是关卡边界。现在只认两个关卡级信号：
        /// 关卡名变化，和关卡进入运行状态。
        /// </summary>
        private void OnStageName(double t, string name)
        {
            if (name == _lastStageName || !IsResolvedStageName(name)) return;

            var prev = _lastStageName;
            _lastStageName = name;

            // 第一次读到名字时不切段——那只是刚拿到引用，不代表换关了
            if (prev == null || !Opt.SegmentByStage) return;
            Segment(t, name);
        }

        private void OnStageStart(double t, bool flag)
        {
            var first = !_hasStageStart;
            var prev = _hasStageStart && _lastStageStart;
            _lastStageStart = flag;
            _hasStageStart = true;

            if (first || prev || !flag || !Opt.SegmentByStage) return;
            Segment(t, null);
        }

        /// <summary>
        /// 切一段。<paramref name="changedName"/> 是关卡名变化触发时的新名字；由开始信号触发时为 null，
        /// 此时用最近读到的关卡名——自动重复挑战同一关时名字不会变，但名字是已知的，
        /// 不该退回「关卡 #n」这种计数，而是给同名的段编序号（关卡 3-2、关卡 3-2 #2 …）。
        /// </summary>
        private void Segment(double t, string changedName)
        {
            var name = changedName ?? _lastStageName;
            var sinceCut = t - _lastSegmentAt;

            // 标志先切了段、关卡名随后才刷新：这是同一次换关，给刚切的段改名
            if (changedName != null && _lastCutByFlag && sinceCut < RelabelWindowSeconds)
            {
                if (name != _segName) Relabel(name);
                return;
            }
            if (sinceCut < DebounceSeconds) return;

            _lastSegmentAt = t;
            _lastCutByFlag = changedName == null;

            if (string.IsNullOrEmpty(name))
            {
                _stageCount++;
                _segName = null;
                _segRun = 0;
                BeginStage(t, null, 0, _stageCount);
            }
            else
            {
                if (name == _segName) _segRun++;
                else { _segName = name; _segRun = 1; }
                BeginStage(t, _segName, _segRun, 0);
            }
        }

        /// <summary>刚切的那段被当成了上一关的重复，其实是新关：改名，序号从 1 起。</summary>
        private void Relabel(string name)
        {
            _segName = name;
            _segRun = 1;
            var c = Session.Current;
            c.StageName = name;
            c.Run = 1;
            c.StageNo = 0;
            Relabeled?.Invoke(c);
        }

        private void BeginStage(double t, string stageName, int run, int stageNo)
        {
            var c = Session.Current;
            if (c.IsEmpty)
            {
                // 上一段是空的就直接改标签，别平白多出一堆空战斗
                c.StartTime = t;
                c.LastActivityTime = t;
            }
            else
            {
                Roll(t);
                c = Session.Current;
            }

            c.StageName = stageName;
            c.Run = run;
            c.StageNo = stageNo;
            Started?.Invoke(c);
        }

        /// <summary>
        /// 超出 <see cref="Options.MaxEncounters"/> 的旧段卸载详细数据（从新往旧数，留最近的那些）。
        /// 摘要不动，列表照样完整。上限调大不会把已卸载的装回来——要看时从日志重新载入。
        /// </summary>
        public void UnloadOld()
        {
            var max = Opt.MaxEncounters;
            if (max <= 0) return;

            var kept = 0;
            for (var i = Session.Records.Count - 1; i >= 0; i--)
            {
                var r = Session.Records[i];
                if (r.Detail == null) continue;
                if (++kept > max) r.Detail = null;
            }
        }

        /// <summary>结束当前段、另起一段。旧段非空就收进列表，超出上限的卸载详细数据。</summary>
        private void Roll(double t)
        {
            var old = Session.Current;
            if (old != null && !old.IsEmpty)
            {
                Session.Records.Add(EncounterRecord.Of(old));
                UnloadOld();
                Closed?.Invoke(old);
            }

            _encounterCounter++;
            Session.Current = new Encounter { Index = _encounterCounter, StartTime = t, LastActivityTime = t };
        }
    }
}

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

// 游戏类型别名和所有混淆名统一在 GameSymbols.cs。
// 这里只剩 hook 的逻辑：为什么挂这个方法、Prefix/Postfix 各拿什么。

namespace TbhCombatTracker
{
    internal static class Patches
    {
        // 1.4.0 在结算方法里先读直接攻击者，再调受击方的 ChangeHp。
        // DamageInfo 以 in 参数传入结算方法，不能让 Harmony 将这个原生结构体指针按对象引用封送。
        // 从无参实例方法取已装箱的命中信息，实际计数只在 ChangeHp 成功返回后进行。
        [ThreadStatic] private static (GDamageInfo Hit, IntPtr Source) _pending;

        /// <summary>挂全部 hook。返回主 hook（伤害入口）是否成功——失败就意味着统计不可用。</summary>
        public static bool ApplyAll(Harmony harmony)
        {
            var ok = TryPatch(harmony, () => typeof(GMonsterHealth), nameof(GameSymbols.ChangeHp),
                prefix: nameof(HpDelta_Pre), postfix: nameof(MonsterHealth_HpDelta_Post));
            if (!ok)
                Mod.Log.Error("怪物扣血入口挂载失败，无法统计输出。请检查游戏版本和符号表。");

            // 受击反馈有可能再次读取攻击者，必须能在本次结算结束时清掉未消费的读取。
            if (!TryPatch(harmony, () => typeof(GUnit), nameof(GameSymbols.HitCompleted),
                    postfix: nameof(HitCompleted_Post)) ||
                !TryPatch(harmony, () => typeof(GDamageInfo), nameof(GameSymbols.DirectAttacker),
                    postfix: nameof(DirectAttacker_Post)))
                Mod.Log.Warning("命中明细挂载失败，仍统计血量变化，缺少暴击、类型、属性和技能拆分。");

            if (Mod.Config.TrackIncoming.Value || Mod.Config.TrackHealing.Value)
            {
                if (!TryPatch(harmony, () => typeof(GHeroHealth), nameof(GameSymbols.ChangeHp),
                        prefix: nameof(HpDelta_Pre), postfix: nameof(HeroHealth_HpDelta_Post)))
                    Mod.Log.Warning("英雄血量入口挂载失败，无法统计承伤和治疗。");
            }

            if (Mod.Config.TrackHealing.Value)
            {
                TryPatch(harmony, () => typeof(GPriestHeal), nameof(GameSymbols.SkillExecute),
                    prefix: nameof(PriestHeal_Pre), finalizer: nameof(PriestHeal_Fin));
                TryPatch(harmony, () => typeof(GUnit), nameof(GameSymbols.OnKilled),
                    prefix: nameof(UnitOnKilled_Pre), finalizer: nameof(UnitOnKilled_Fin));
                TryPatch(harmony, () => typeof(GUnitHealth), nameof(GameSymbols.HealFunnel),
                    prefix: nameof(HealFunnel_Pre), finalizer: nameof(HealFunnel_Fin));
                TryPatch(harmony, () => typeof(GPriestSanctuary), nameof(GameSymbols.SkillExecute),
                    prefix: nameof(Sanctuary_Pre), finalizer: nameof(Sanctuary_Fin));
            }

            if (Mod.Config.DiagnosticMode.Value)
            {
                try { Diagnostics.Apply(harmony); }
                catch (Exception e) { Mod.Log.Error($"诊断模式挂载失败：{e.GetType().Name}: {e.Message}"); }
            }

            return ok;
        }

        /// <summary>
        /// 已挂载的原生函数地址。IL2CPP 会把方法体相同的函数去重成同一段机器码，
        /// 对同一地址挂两次 detour 会无限递归栈溢出（详见 <see cref="Il2CppUtil.NativePointer"/>）。
        /// 游戏更新后独立实现也可能变成共享实现。
        /// </summary>
        private static readonly Dictionary<IntPtr, string> PatchedNative = new Dictionary<IntPtr, string>();

        /// <summary>
        /// 目标类型用 <c>() =&gt; typeof(X)</c> 传进来，而不是直接传 <c>typeof(X)</c>。
        ///
        /// 原因是 .NET 的 JIT：一个方法体里只要**引用**了某个类型，编译这个方法时就要把它
        /// 加载进来。游戏更新把 <c>pq</c> 改成别的名字之后，<c>typeof(pq)</c> 所在的整个方法
        /// 在 JIT 阶段就抛 <c>TypeLoadException</c>——连第一行都跑不到。1.2.4 更新时
        /// v0.2.2 就是这样整个插件加载失败的：窗口不出现，什么提示都没有。
        ///
        /// 把 <c>typeof</c> 放进 lambda，它就成了另一个方法，只在被调用时才 JIT；
        /// 失败发生在下面的 try 里，只影响这一个 hook。
        /// </summary>
        private static bool TryPatch(Harmony harmony, Func<Type> targetType, string symbol,
                                     string prefix = null, string postfix = null, string finalizer = null)
        {
            var label = "?";
            var method = symbol;
            try
            {
                var target = targetType();
                label = target.FullName;
                // 1.4.2 将原来的取攻击者方法名复用为 void(EDamageAttribute)。
                // 挂载前先按 sigcheck 使用的同一份签名核对，防止误挂同名方法。
                var field = typeof(GameSymbols).GetField(symbol);
                method = (string)field.GetRawConstantValue();
                var signature = field.GetCustomAttribute<HookSignatureAttribute>();
                const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Instance |
                                           BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.ExactBinding;
                var original = target.GetMethod(method, flags, null, signature.Parameters, null);
                if (original == null || original.ReturnType != signature.ReturnType)
                {
                    var args = string.Join(", ", Array.ConvertAll(signature.Parameters, p => p.Name));
                    Mod.Log.Error($"找不到匹配签名的方法 {signature.ReturnType.Name} {label}.{method}({args})");
                    return false;
                }

                if (Array.Exists(original.GetParameters(), p => p.ParameterType.IsByRef))
                {
                    Mod.Log.Error($"跳过带引用参数的方法 {target.FullName}.{method}，请重新核对 IL2CPP 签名。");
                    return false;
                }

                var native = Il2CppUtil.NativePointer(original);
                if (native != IntPtr.Zero)
                {
                    if (PatchedNative.TryGetValue(native, out var owner))
                    {
                        Mod.Log.Error(
                            $"{target.FullName}.{method} 与 {owner} 被 IL2CPP 去重到同一段机器码 " +
                            $"(0x{native.ToInt64():X})，跳过以免双重 detour 导致栈溢出。" +
                            "游戏更新后方法体可能变得相同，需要重新挑 hook 点。");
                        return false;
                    }
                    PatchedNative[native] = $"{target.FullName}.{method}";
                }

                harmony.Patch(original,
                    prefix: Hook(prefix),
                    postfix: Hook(postfix),
                    finalizer: Hook(finalizer));

                // 连签名一起打出来。混淆名会随游戏更新平移，可能出现"名字还在、含义变了"
                // 的情况（1.2.2 里 ActiveSkill.bilm 就从 Unit 变成了 int）。
                // 日志里带上参数类型，这种错位一眼就能看出来，不用等统计数字不对才发现。
                var sig = string.Join(", ", Array.ConvertAll(
                    original.GetParameters(), x => x.ParameterType.Name));
                Mod.Log.Msg($"已挂载 {target.FullName}.{method}({sig})");
                return true;
            }
            catch (TypeLoadException e)
            {
                Mod.Log.Error($"挂载 {label}.{method} 失败：类型不存在（{e.Message}）。游戏很可能已更新。");
                return false;
            }
            catch (Exception e)
            {
                Mod.Log.Error($"挂载 {label}.{method} 失败：{e}");
                return false;
            }
        }

        private static HarmonyMethod Hook(string name)
            => name == null ? null : new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Patches), name));

        // ------------------------------------------------------------------
        // 参数名必须和游戏里的形参名逐字一致（a / b / c），Harmony 是按名字注入的。
        // ------------------------------------------------------------------

        private static void DirectAttacker_Post(GDamageInfo __instance, GUnit __result)
        {
            try
            {
                _pending = default;
                if (__instance.ReceiveResult == GDamageReceive.Landed && __instance.ReceivedDamage > 0f)
                    _pending = (__instance, __result?.Pointer ?? IntPtr.Zero);
            }
            catch (Exception e) { LogOnceInternal("DirectAttacker_Post", e); }
        }

        private static void HitCompleted_Post()
        {
            try { _pending = default; }
            catch (Exception e) { LogOnceInternal("HitCompleted_Post", e); }
        }

        // 命中和扣血之间可能先回血。扣血时取走快照，避免原方法中的嵌套命中覆盖本次明细。
        private static void HpDelta_Pre(GUnitHealth __instance, float a, GUnit b, out GDamageInfo __state)
        {
            __state = default;
            try
            {
                if (a >= 0f) return;
                var (hit, source) = _pending;
                _pending = default;
                if (hit != null && hit.ReceivedDamage == -a && source == (b?.Pointer ?? IntPtr.Zero)
                    && GameSymbols.TargetOf(hit)?.UnitHealthController?.Pointer == __instance.Pointer)
                    __state = hit;
            }
            catch (Exception e) { LogOnceInternal("HpDelta_Pre", e); }
        }

        // 独立容错，分类/本地化读取失败也要记下这笔血量变化。
        private static DamageContext DescribeHit(GDamageInfo hit, ref GUnit attacker)
        {
            var ctx = default(DamageContext);
            if (hit == null) return ctx;
            try
            {
                // 反伤、持续伤害等路径会给血量入口传空来源，命中本身仍可能保留攻击者。
                attacker ??= hit.Attacker;
                ctx.IsCritical = hit.IsCritical;
                ctx.DamageAttribute = (int)hit.DamageAttribute;
                ctx.OriginDamage = hit.OriginDamage;
                ctx.Valid = true;
                var info = GameSymbols.SkillInfoOf(hit);
                ctx.DamageType = (int)(info?.DamageDeliveryType ?? 0);
                if (Mod.Config.TrackSkills.Value)
                    ctx.Skill = SkillTracker.For(info?.SkillNameKey,
                        hit.DamageSource == GDamageSource.Direct && attacker?.TryCast<GMonster>() != null);
            }
            catch (Exception e) { LogOnceInternal("DescribeHit", e); }
            return ctx;
        }

        private static void MonsterHealth_HpDelta_Post(GMonsterHealth __instance, float a, GUnit b,
                                                        GDamageInfo __state)
        {
            try
            {
                if (__instance == null || a >= 0f) return;
                var ctx = DescribeHit(__state, ref b);
                var source = b != null ? Naming.RefOf(b) : default;
                DamageTracker.RecordOutgoing(source, Naming.PlainRef(__instance, 'M'), -a, ctx);
            }
            catch (Exception e) { LogOnceInternal("MonsterHealth_HpDelta_Post", e); }
        }

        private static void HeroHealth_HpDelta_Post(GHeroHealth __instance, float a, GUnit b,
                                                     GDamageInfo __state)
        {
            try
            {
                if (__instance == null) return;
                if (a < 0f && Mod.Config.TrackIncoming.Value)
                {
                    var ctx = DescribeHit(__state, ref b);
                    var attacker = b != null ? Naming.PlainRef(b, b.TryCast<GMonster>() != null ? 'M' : 'O') : default;
                    DamageTracker.RecordIncoming(HeroRef(__instance), attacker, -a, ctx);
                }
                else if (a > 0f && Mod.Config.TrackHealing.Value)
                    RecordHeal(__instance, a);
            }
            catch (Exception e) { LogOnceInternal("HeroHealth_HpDelta_Post", e); }
        }

        /// <summary>
        /// 把一次实际生效的恢复计入统计。
        /// 技能治疗归施法者（和伤害归攻击者一致），自愈类归被恢复的单位自己。
        /// </summary>
        private static void RecordHeal(GHeroHealth health, float amount)
        {
            var kind = Healing.Resolve();

            // 技能治疗归施法者（和伤害归攻击者一致）。括号内能直接拿到；
            // 延迟落地的那部分靠记住的"最近一次施法者"补上。
            // Sanctuary 也必须算进来——漏了它，圣域的治疗会被记到被治疗者头上。
            var isSkill = kind == HealKind.PriestHeal
                       || kind == HealKind.Sanctuary
                       || kind == HealKind.Skill;

            // 事件里 A 是被恢复的英雄，B 是归因到的施法者（0 = 自愈，算 A 自己的）。
            //
            // 【必须用英雄的实例 id，不能用血量组件的】
            // 施法者那边用的是英雄 id（caster.InstanceId），被恢复的一方若用 health.GetInstanceID()
            // 就成了两个不同的键，同一个牧师会在面板上裂成两张卡片——自愈一张、技能治疗一张。
            var caster = default(UnitRef);
            if (isSkill && Healing.TryGetCaster(out var c)) caster = Naming.RefOf(c);
            else if (isSkill && Healing.TryGetLastCaster(out var last)) caster = Naming.RefOf(last);

            // 判定用到的原始事实也记下：以后改进分类规则，旧日志也能重新分类
            sbyte flagB = -1, flagC = -1;
            if (Healing.InFunnel)
            {
                flagB = (sbyte)(Healing.FlagB ? 1 : 0);
                flagC = (sbyte)(Healing.FlagC ? 1 : 0);
            }
            DamageTracker.RecordHealing(HeroRef(health), caster, amount, kind,
                                        flagB, flagC, (int)Healing.CurrentKind);

            if (Mod.Config.HealingDebug.Value)
            {
                // 自然回复可以直接改血，只有已识别出其他来源时才提示。
                if (!Healing.InFunnel && kind != HealKind.Regen)
                    LogOnceInternal("回血未经过治疗入口",
                        new Exception($"amount={amount:0.##} kind={Healing.KindName((int)kind)}"));

                // 括号和标志位不一致时记一条——分类依据出问题时能第一时间发现
                var bracket = Healing.CurrentKind;
                if (Healing.InFunnel && bracket != kind &&
                    bracket != HealKind.Regen)
                    Mod.Log.Msg($"[heal] 判定分歧: 括号={Healing.KindName((int)bracket)} " +
                                $"标志=({Healing.FlagB},{Healing.FlagC})->{Healing.KindName((int)kind)}");
            }
        }

        /// <summary>
        /// 取血量组件背后那个英雄的实例 id。统计的键必须始终是**英雄**，
        /// 不能有时用英雄、有时用血量组件，否则同一个人会被拆成两条记录。
        /// </summary>
        private static int HeroIdOf(GHeroHealth health)
        {
            try
            {
                var hero = GameSymbols.HeroOf(health);
                if (hero != null) return hero.GetInstanceID();
            }
            catch { /* 退回组件 id 总比崩了强 */ }

            return health != null ? health.GetInstanceID() : 0;
        }

        /// <summary>英雄血条背后那个英雄，作为事件里的单位（id 用英雄的，见 <see cref="HeroIdOf"/>）。</summary>
        private static UnitRef HeroRef(GHeroHealth health)
        {
            var who = Naming.ForHealth(health);
            return new UnitRef
            {
                Id = HeroIdOf(health), Kind = 'H', ClassType = who.ClassType, Key = who.Key, Name = who.Name,
            };
        }

        // ---- 三个上游括号。用 __state 保存/恢复，天然支持嵌套 ----

        /// <summary>只用于诊断日志：取不到名字就写 "?"，绝不因为打日志把游戏搞崩。</summary>
        private static string SafeName(GHero hero)
        {
            try { return hero != null ? Naming.For(hero).Name : "?"; }
            catch { return "?"; }
        }

        /// <summary>同上，取血量组件背后那个单位的名字。</summary>
        private static string SafeTargetName(GUnitHealth health)
        {
            try { return health != null ? Naming.ForHealth(health).Name : "?"; }
            catch { return "?"; }
        }

        /// <summary>
        /// 牧师「治愈」。
        ///
        /// 施法者取 <see cref="GameSymbols.OwnerOf"/>（技能的拥有者），**不能**取 <see cref="GameSymbols.HealTargetOf"/>。
        /// 后者是这次治疗的**目标**，取了它就会把治疗量记到被治疗的友军头上——
        /// 面板上于是出现「友军自己治疗了自己」，牧师反而没有数据。
        ///
        /// 怎么确定那个字段是目标而不是施法者：施法者在基类里已经有两份了
        /// （ActiveSkill 偏移 0x38 的 Unit，HeroActiveSkill 偏移 0x78 的 Hero），
        /// 子类没有理由再存第三份。而且 <c>PriestSanctuary</c> 在同一个偏移 0x80 上存的是
        /// 治疗场对象——两个技能都是在这个位置存「这次作用在什么东西上」。
        ///
        /// 这个错误从 1.01.05 就在（当时字段叫 bhfz），不是 1.2.0 改名引入的。
        /// 圣域那条路径一直取的是拥有者，所以只有「治愈」错，「圣域」是对的。
        /// </summary>
        private static void PriestHeal_Pre(GPriestHeal __instance,
                                           out (HealKind, SourceIdentity, bool) __state)
        {
            __state = default;
            try
            {
                var hero = GameSymbols.OwnerOf(__instance)?.TryCast<GHero>();
                if (hero != null)
                {
                    // 治疗延迟落地，括号跨不过去，所以额外记住施法者
                    Healing.RememberCaster(Naming.For(hero));
                    __state = Healing.Enter(HealKind.PriestHeal, Naming.For(hero));
                }
                else
                {
                    __state = Healing.Enter(HealKind.PriestHeal);
                }

                if (Mod.Config.HealingDebug.Value)
                {
                    // 顺带把目标打出来：施法者和目标应当是**两个不同的名字**，
                    // 一样就说明又取错字段了。
                    var target = SafeName(GameSymbols.HealTargetOf(__instance));
                    Mod.Log.Msg($"[heal] PriestHeal.{GameSymbols.SkillExecute}() 施法者={SafeName(hero)} 目标={target}");
                }
            }
            catch (Exception e)
            {
                LogOnceInternal("PriestHeal_Pre", e);
            }
        }

        /// <summary>用 Finalizer 而不是 Postfix：原方法抛异常时也要把括号恢复掉。</summary>
        private static Exception PriestHeal_Fin((HealKind, SourceIdentity, bool) __state,
                                                Exception __exception)
        {
            try { Healing.Restore(__state); }
            catch (Exception e) { LogOnceInternal("PriestHeal_Fin", e); }
            return __exception;
        }

        /// <summary>牧师「圣域」。</summary>
        private static void Sanctuary_Pre(GPriestSanctuary __instance,
                                          out (HealKind, SourceIdentity, bool) __state)
        {
            __state = default;
            try
            {
                var hero = GameSymbols.OwnerOf(__instance)?.TryCast<GHero>();
                if (hero != null)
                {
                    Healing.RememberCaster(Naming.For(hero));
                    __state = Healing.Enter(HealKind.Sanctuary, Naming.For(hero));
                }
                else
                {
                    __state = Healing.Enter(HealKind.Sanctuary);
                }

                if (Mod.Config.HealingDebug.Value)
                    Mod.Log.Msg($"[heal] PriestSanctuary.{GameSymbols.SkillExecute}() 施法者={SafeName(hero)}");
            }
            catch (Exception e)
            {
                LogOnceInternal("Sanctuary_Pre", e);
            }
        }

        private static Exception Sanctuary_Fin((HealKind, SourceIdentity, bool) __state,
                                               Exception __exception)
        {
            try { Healing.Restore(__state); }
            catch (Exception e) { LogOnceInternal("Sanctuary_Fin", e); }
            return __exception;
        }

        /// <summary>击杀时触发的恢复 = 处决回复。</summary>
        private static void UnitOnKilled_Pre(out (HealKind, SourceIdentity, bool) __state)
        {
            __state = default;
            try { __state = Healing.Enter(HealKind.OnKill); }
            catch (Exception e) { LogOnceInternal("UnitOnKilled_Pre", e); }
        }

        private static Exception UnitOnKilled_Fin((HealKind, SourceIdentity, bool) __state,
                                                  Exception __exception)
        {
            try { Healing.Restore(__state); }
            catch (Exception e) { LogOnceInternal("UnitOnKilled_Fin", e); }
            return __exception;
        }

        /// <summary>
        /// 记录治疗入口的两个标志位，区分自然、战斗和技能回复。
        ///
        /// 【这里出过大事】1.2.2 更新后 <c>pl.bdvr</c> 改名，下面那行调试日志抛
        /// <c>MissingMethodException</c>。它当时没有 try/catch，异常漏进了 Harmony 的
        /// Prefix —— **Prefix 抛异常，原方法就不执行**，于是游戏里所有生命恢复全部失效，
        /// 玩家看到的现象是"牧师的治愈不回血"。一个只读统计 Mod 把游戏玩坏了。
        ///
        /// 教训写在 <see cref="LogOnceInternal"/> 上方的说明里：补丁方法是我们和游戏代码
        /// 之间的边界，**边界上一个异常都不许漏过去**。
        /// </summary>
        private static void HealFunnel_Pre(GUnitHealth __instance, float a, bool b, bool c,
                                           out (bool, bool, bool) __state)
        {
            __state = default;
            try
            {
                __state = Healing.EnterFunnel(b, c);

                if (Mod.Config.HealingDebug.Value)
                    Mod.Log.Msg($"[heal] {GameSymbols.HealFunnel}({a:0.##}, {b}, {c}) 目标={SafeTargetName(__instance)} " +
                                $"来源={Healing.KindName((int)Healing.Resolve())}");
            }
            catch (Exception e)
            {
                LogOnceInternal("HealFunnel_Pre", e);
            }
        }

        private static Exception HealFunnel_Fin((bool, bool, bool) __state, Exception __exception)
        {
            try { Healing.RestoreFunnel(__state); }
            catch (Exception e) { LogOnceInternal("HealFunnel_Fin", e); }
            return __exception; // 原样抛回去，不吞游戏的异常
        }

        private static readonly System.Collections.Generic.HashSet<string> Logged =
            new System.Collections.Generic.HashSet<string>();

        internal static void LogOnceInternal(string where, Exception e)
        {
            // hook 在伤害热路径上，一帧可能几十次，绝不能刷屏。
            lock (Logged)
            {
                if (!Logged.Add(where)) return;
            }
            Mod.Log.Error($"{where} 抛异常（后续同类异常将被静默）：{e}");
        }
    }

    /// <summary>一个伤害来源的身份：显示名 + 职业（EEquipClassType，0 表示未知）。</summary>
    internal struct SourceIdentity
    {
        public string Name;
        public int ClassType;
        /// <summary>来源单位的实例 id，0 表示没有具体单位（环境伤害、自然回复等）。</summary>
        public int InstanceId;
        /// <summary>稳定键：GameObject 名去掉 (Clone)，如 Hero_201。写进日志，不随语言变。</summary>
        public string Key;
        public bool IsHero;

        public static SourceIdentity Plain(string name) => new SourceIdentity { Name = name };
    }

    /// <summary>给伤害来源取一个人能看懂的名字和职业，并缓存，避免每次命中都做反射。</summary>
    internal static class Naming
    {
        private static readonly System.Collections.Generic.Dictionary<int, SourceIdentity> Cache =
            new System.Collections.Generic.Dictionary<int, SourceIdentity>();

        public static SourceIdentity For(GUnit unit)
        {
            var id = unit.GetInstanceID();
            lock (Cache)
            {
                if (Cache.TryGetValue(id, out var cached)) return cached;
            }

            var identity = Resolve(unit);
            identity.InstanceId = id;

            lock (Cache) Cache[id] = identity;
            return identity;
        }

        /// <summary>单位 → 事件里的单位引用（英雄带职业和本地化名）。</summary>
        public static UnitRef RefOf(GUnit unit) => RefOf(For(unit));

        public static UnitRef RefOf(SourceIdentity s) => new UnitRef
        {
            Id = s.InstanceId, Kind = s.IsHero ? 'H' : 'O', ClassType = s.ClassType, Key = s.Key, Name = s.Name,
        };

        /// <summary>
        /// 怪物这类数量多、只需要名字的单位：id + GameObject 名，不做英雄解析、不加重名后缀。
        /// 怪物一波一波地刷，缓存满了直接清空。
        /// </summary>
        public static UnitRef PlainRef(UnityEngine.Object o, char kind)
        {
            var id = o.GetInstanceID();
            string name;
            lock (PlainNames)
            {
                PlainNames.TryGetValue(id, out name);
            }
            if (name == null)
            {
                name = Clean(SafeGameObjectName(o)) ?? $"Unit#{id}";
                lock (PlainNames)
                {
                    if (PlainNames.Count > 8192) PlainNames.Clear();
                    PlainNames[id] = name;
                }
            }
            return new UnitRef { Id = id, Kind = kind, Key = name, Name = name };
        }

        private static readonly System.Collections.Generic.Dictionary<int, string> PlainNames =
            new System.Collections.Generic.Dictionary<int, string>();

        public static SourceIdentity ForHealth(GUnitHealth health)
        {
            var id = health.GetInstanceID();
            lock (Cache)
            {
                if (Cache.TryGetValue(id, out var cached)) return cached;
            }

            // HeroHealth 持有它服务的那个 Hero，顺着它去解析职业，
            // 否则承伤面板只会显示 Hero_401 这种 GameObject 名。
            // 注意复用 For(hero)：它按**英雄**的实例 id 缓存，所以同一个英雄在
            // 输出面板和承伤面板拿到的是同一份身份，不会被重名后缀判成两个人。
            SourceIdentity identity;
            var hero = SafeHeroOf(health);
            if (hero != null)
            {
                identity = For(hero);
            }
            else
            {
                identity = SourceIdentity.Plain(Clean(SafeGameObjectName(health)) ?? $"Unit#{id}");
                identity.Key = identity.Name;
                identity.InstanceId = id;
            }

            lock (Cache) Cache[id] = identity;
            return identity;
        }

        /// <summary>本地化到的职业名，索引是 EEquipClassType；没查到的位置为 null。</summary>
        internal static readonly string[] LocalizedJobName = new string[JobTable.Count];

        /// <summary>同名单位出现第几个，用来给重复名字加 #2 / #3 后缀。</summary>
        private static readonly System.Collections.Generic.Dictionary<string, int> NameSeq =
            new System.Collections.Generic.Dictionary<string, int>();

        private static SourceIdentity Resolve(GUnit unit)
        {
            var hero = unit.TryCast<GHero>();

            // 实测 GameObject 名形如 Hero_301(Clone) / Monster_30043(Clone)。
            var baseName = Clean(SafeGameObjectName(unit)) ?? (hero != null ? "Hero" : "Unit");
            var classType = hero != null ? ReadClassType(hero, baseName) : 0;

            // 优先用游戏本地化的职业名，其次是内置中文表，最后才是 GameObject 名
            var label = (classType > 0 && classType < LocalizedJobName.Length
                            ? LocalizedJobName[classType] : null)
                        ?? JobTable.Label(classType)
                        ?? baseName;

            if (Mod.Config.ProbeMode.Value)
                Probe(unit, baseName);

            // 只有真撞名了才加后缀，避免平时一堆没用的 #A3F
            lock (NameSeq)
            {
                NameSeq.TryGetValue(label, out var n);
                NameSeq[label] = n + 1;
                if (n > 0) label = $"{label}#{n + 1}";
            }

            return new SourceIdentity { Name = label, ClassType = classType, Key = baseName, IsHero = hero != null };
        }

        /// <summary>
        /// 从 Hero.cache → HeroInfoData.ClassType 读职业。
        /// HeroInfoData 的字段没被混淆（HeroKey / ClassType / HeroNameKey / IconPath），
        /// 是权威来源——不要去猜 GameObject 名里的数字。
        /// </summary>
        private static int ReadClassType(GHero hero, string baseName)
        {
            try
            {
                var info = GameSymbols.HeroInfoOf(hero);
                if (info == null) return 0;

                var classType = (int)info.ClassType;

                // 用游戏自己的本地化名，而不是我们硬编码的中文——跟随玩家的语言设置。
                // HeroInfoData.HeroNameKey 是权威的本地化键（实测形如 "HeroName_401"），
                // 查不到才退回硬编码表。
                var localized = Localize.TryGet(info.HeroNameKey);
                if (!string.IsNullOrWhiteSpace(localized))
                    LocalizedJobName[classType] = localized;

                // 每个英雄只会走到这里一次（外层有缓存），打一条方便核对映射关系
                Mod.Log.Msg($"识别英雄 {baseName}: HeroKey={info.HeroKey} " +
                            $"ClassType={info.ClassType}({classType}) " +
                            $"NameKey='{info.HeroNameKey}' -> " +
                            $"{localized ?? JobTable.Label(classType) ?? "?"}" +
                            (localized == null ? "（本地化查不到，用内置名）" : ""));

                return classType;
            }
            catch (Exception e)
            {
                LogOnce("ReadClassType", e);
                return 0;
            }
        }

        /// <summary>
        /// 调试用：把这个 Unit 上几个疑似"名字"的成员全部打出来，
        /// 好确定到底该用 gpz() 还是 gqa() 还是 GameObject 名。见 docs/symbols.md 第 6 节。
        /// </summary>
        private static void LogOnce(string where, Exception e) => Patches.LogOnceInternal(where, e);

        private static void Probe(GUnit unit, string baseName)
        {
            var log = Mod.Log;
            log.Msg($"[probe] instanceId={unit.GetInstanceID()} gameObject='{baseName}' " +
                    $"type={unit.GetIl2CppType().FullName}");

            foreach (var m in new[] { "gpz", "gqa" })
            {
                try
                {
                    var mi = AccessTools.DeclaredMethod(unit.GetType(), m)
                             ?? AccessTools.Method(unit.GetType(), m);
                    if (mi == null || mi.GetParameters().Length != 0) continue;
                    log.Msg($"[probe]   {m}() = '{mi.Invoke(unit, null)}'");
                }
                catch (Exception e)
                {
                    log.Msg($"[probe]   {m}() 调用失败：{e.GetType().Name}");
                }
            }
        }

        /// <summary>从 HeroHealth 取它服务的 Hero；不是英雄血条就返回 null。</summary>
        private static GUnit SafeHeroOf(GUnitHealth health)
        {
            try
            {
                return GameSymbols.HeroOf(health.TryCast<GHeroHealth>());
            }
            catch
            {
                return null;
            }
        }

        private static string SafeGameObjectName(UnityEngine.Object o)
        {
            try { return o.name; } catch { return null; }
        }

        private static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            // Unity 实例化出来的对象名普遍带 "(Clone)" 后缀，看着碍眼
            const string clone = "(Clone)";
            while (s.EndsWith(clone, StringComparison.Ordinal))
                s = s.Substring(0, s.Length - clone.Length).TrimEnd();
            return s.Length == 0 ? null : s;
        }
    }
}

// ============================================================================
//  游戏符号表 —— 类型、挂载入口和字段访问器
//
//  游戏用 GUPS.Obfuscator，方法名 / 字段名 / 内部类名每次更新都可能变。
//  所有混淆名只允许出现在这里：
//    1. 类型别名（global using，对整个项目生效）
//    2. Harmony 入口及签名（[Hook] 和 [HookSignature] 标注的常量）
//    3. 字段 / 属性访问器（混淆的成员名藏在方法体里）
//
//  每一条后面写着"怎么重新定位"的判据；完整方法论见 docs/symbols.md 第 11 节。
//  改完构建，跑 `dotnet run --project tools/sigcheck`：它直接读构建出的 DLL，
//  核对这里引用的每一个类型和成员在当前 interop 里是否还在——不需要再维护第二份清单。
//
//  【生存路径】Plugin.Load / TrackerBehaviour / Ui.* / UpdateNotice 这条路上的代码
//  不引用这里的任何别名——类型不存在时它们照样要跑，见 docs/DEVELOPMENT.md「五条硬规则」。
// ============================================================================

// ---------------------------------------------------------------- 类型
// 未混淆（顶层单位类、public struct、数据类）——历次更新都没变过
global using GUnit = TaskbarHero.Unit;
global using GHero = TaskbarHero.Hero;
global using GMonster = TaskbarHero.Monster;
global using GDamageInfo = TaskbarHero.DamageInfo;
global using GPriestHeal = TaskbarHero.Combat.PriestHeal;
global using GPriestSanctuary = TaskbarHero.Combat.PriestSanctuary;
global using GActiveSkill = TaskbarHero.Combat.ActiveSkill;
global using GHeroActiveSkill = TaskbarHero.Combat.HeroActiveSkill;
global using GDamageReceive = TaskbarHero.EDamageReceive;
global using GDamageSource = TaskbarHero.EDamageSource;
global using GStageManager = TaskbarHero.StageManager;
global using GStageState = TaskbarHero.EStageState;
global using GStageRunState = TaskbarHero.EStageRunState;
global using GUiStage = TaskbarHero.UI_Stage;
global using GHeroInfoData = TaskbarHero.Data.HeroInfoData;
global using GSkillInfoData = TaskbarHero.Data.SkillInfoData;

// 混淆的（全局命名空间，两三个小写字母）——每次更新都要重新定位
global using GUnitHealth = global::qa;      // Unit.UnitHealthController 的类型，包含 HealthRegenAsync 状态机
global using GHeroHealth = global::pw;      // 持有 Hero 的血量控制器
global using GMonsterHealth = global::py;   // 持有 Monster 的血量控制器
global using GLoc = global::om;             // 本地化包装类
global using GHealField = global::chj;      // PriestSanctuary 偏移 0x80 的治疗场

using System;

namespace TbhCombatTracker
{
    /// <summary>
    /// 标在方法名常量上：Harmony 会在这些类型上按名字找它。
    /// sigcheck 从编译产物里读这个特性，据此核对方法是否仍在这些类型上声明。
    /// 只是元数据，运行时没人反射它，类型不存在也不会出事。
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    internal sealed class HookAttribute : Attribute
    {
        public Type[] Types { get; }
        public HookAttribute(params Type[] types) => Types = types;
    }

    // 与目标类型列表分开，运行时只读签名，避免另一个覆写的类型改名后连带影响当前入口。
    [AttributeUsage(AttributeTargets.Field)]
    internal sealed class HookSignatureAttribute : Attribute
    {
        public Type ReturnType { get; }
        public Type[] Parameters { get; }

        public HookSignatureAttribute(Type returnType, params Type[] parameters)
        {
            ReturnType = returnType;
            Parameters = parameters;
        }
    }

    internal static class GameSymbols
    {
        // ------------------------------------------------------------ Harmony 按名字找的方法

        /// <summary>UnitHealth.ChangeHp(float delta, Unit source)：负 = 伤害，正 = 治疗。
        /// 怪物和英雄各有覆写，部分分支会调基类，只挂覆写。</summary>
        [Hook(typeof(GMonsterHealth), typeof(GHeroHealth))]
        [HookSignature(typeof(void), typeof(float), typeof(GUnit))]
        public const string ChangeHp = "igj";

        /// <summary>命中结算在扣血前读取直接攻击者，并把返回值作为 ChangeHp 的第二个参数。</summary>
        [Hook(typeof(GDamageInfo))]
        [HookSignature(typeof(GUnit))]
        public const string DirectAttacker = "ocv";

        /// <summary>目标在扣血及受击效果结束后递增命中计数。</summary>
        [Hook(typeof(GUnit))]
        [HookSignature(typeof(void))]
        public const string HitCompleted = "imc";

        /// <summary>Unit 的击杀方法 bool (Unit)，经血量控制器的无参方法触发处决回复。</summary>
        [Hook(typeof(GUnit))]
        [HookSignature(typeof(bool), typeof(GUnit))]
        public const string OnKilled = "ifm";

        /// <summary>战斗回复、处决回复和牧师治疗共用的入口 (float, bool, bool)。</summary>
        [Hook(typeof(GUnitHealth))]
        [HookSignature(typeof(void), typeof(float), typeof(bool), typeof(bool))]
        public const string HealFunnel = "ink";

        /// <summary>技能执行入口 override void ()。判据：PriestHeal / PriestSanctuary 各自覆写、RVA 互异。</summary>
        [Hook(typeof(GPriestHeal), typeof(GPriestSanctuary))]
        [HookSignature(typeof(void))]
        public const string SkillExecute = "ntk";

        // ------------------------------------------------------------ 字段 / 属性访问器
        // 混淆的成员名集中在这里。

        /// <summary>HeroHealth 服务的那个 Hero。判据：HeroHealth 上唯一的 Hero 字段（偏移 0x60）。</summary>
        public static GHero HeroOf(GHeroHealth health) => health?.bssb;

        /// <summary>技能的施法者。判据：ActiveSkill 偏移 0x38 的 Unit 字段（HeroActiveSkill 0x78 还有一份 Hero，同一个人）。
        /// ⚠ 1.2.8 里旧名 bizb 还在，但成了 0x2C 的 int——按名字查存在与否会误判，必须核对类型和偏移。</summary>
        public static GUnit OwnerOf(GActiveSkill skill) => skill?.cezx;

        /// <summary>「治愈」这次的目标。判据：PriestHeal 偏移 0x80 的 Hero 字段——施法者在基类里已有两份，
        /// 子类这份只能是目标；PriestSanctuary 同一偏移放的是治疗场对象。**不是施法者，别拿去归因。**</summary>
        public static GHero HealTargetOf(GPriestHeal skill) => skill?.cerq;

        /// <summary>英雄的静态数据（职业、名字键）。判据：Hero.cache（未混淆）的类型上唯一的 HeroInfoData 字段（0x30）。</summary>
        public static GHeroInfoData HeroInfoOf(GHero hero) => hero?.cache?.bxhr;

        /// <summary>命中携带的技能缓存，偏移 0x10 的字段是 SkillInfoData。</summary>
        public static GSkillInfoData SkillInfoOf(GDamageInfo hit) => hit.SkillCache?.bxju;

        /// <summary>与结算时相同，先从受击对象接口取到对应单位。</summary>
        public static GUnit TargetOf(GDamageInfo hit) => hit.Target?.cqyg;

        /// <summary>查本地化表，返回玩家当前语言。判据：GLoc 五个方法在 dump 里的顺序
        /// 对应 1.01.05 的 gft/gfu/gfv/gfw/gfx，第三个是走本地化表的那个。</summary>
        public static string Localized(string key) => GLoc.hqv(key);

        /// <summary>可用语言列表第一项的文本，只作兜底。判据：五个方法里的第一个。</summary>
        public static string SourceText(string key) => GLoc.hqt(key);
    }
}

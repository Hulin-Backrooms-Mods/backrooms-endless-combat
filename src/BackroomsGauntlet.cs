using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using BackroomsWorkshop;

namespace BackroomsGauntlet
{
    [BepInPlugin(PluginId, "Backrooms Endless Combat", "0.1.2")]
    public sealed class Gauntlet : BaseUnityPlugin
    {
        private const string PluginId = "local.hulin.endlesscombat";
        private const string RewardPrefix = "endless_combat_reward_";
        private const string ShopId = "endless_combat_shop";
        private static Gauntlet active;
        private Harmony harmony;
        private UnityEngine.Object game;
        private object server;
        private MethodInfo combat, shop, encounter, backdrop, enemyLookup, itemLookup, xp, xpNeeded, harm, remove, sync, log, publish, end;
        private bool armed, busy, usable, rewardTaken;
        private int depth, step, bossHealth;
        private readonly System.Random random = new System.Random();
        private Floor[] pool;
        private Floor current;
        private object[] supplies;
        private string notice;
        private GUIStyle button, badge;
        private Font font;

        private sealed class Floor
        {
            internal object Level;
            internal object[] Mobs, Bosses;
        }

        private void Awake()
        {
            try
            {
                var s = Game.TypeOf("GameServer");
                var p = Game.TypeOf("GameServer+Player");
                var c = Game.TypeOf("GameContent");
                var list = typeof(List<>).MakeGenericType(p);
                combat = Game.Method(s, "StartCombat", typeof(string[]), Game.TypeOf("Aftermath"), typeof(string), list);
                shop = Game.Method(s, "StartShop", Game.TypeOf("ShopDef"));
                encounter = Game.Method(s, "StartEvent", Game.TypeOf("EventDef"), typeof(bool));
                backdrop = Game.Method(s, "SetBackdrop", typeof(string));
                enemyLookup = Game.Method(c, "Enemy", typeof(string));
                itemLookup = Game.Method(Game.TypeOf("Items"), "Get", typeof(string));
                xp = Game.Method(s, "GainXp", p, typeof(int));
                xpNeeded = Game.Method(c, "XpToNext", typeof(int));
                harm = Game.Method(c, "HarmfulCondition", typeof(string));
                remove = Game.Method(s, "RemoveTrait", p, typeof(string));
                sync = Game.Method(s, "SyncMaxStats", p);
                log = Game.Method(s, "Log", typeof(string));
                publish = Game.Method(Game.TypeOf("BackroomsGame"), "BroadcastState");
                end = Game.Method(s, "EndGame", typeof(bool), typeof(string));
                harmony = new Harmony(PluginId);
                Patch(Game.Method(s, "EnterLevel", typeof(string)), "Entering");
                Patch(Game.Method(s, "BeginExplore"), "Entering");
                Patch(Game.Method(s, "FinishNode", typeof(int)), "FinishStep");
                Patch(Game.Method(s, "Learn", typeof(string)), "Reward");
                Patch(Game.Method(s, "EndCombat", typeof(bool)), "BattleEnded");
                harmony.Patch(Game.Method(Game.TypeOf("Selling"), "Buys", Game.TypeOf("ShopDef")),
                    postfix: Hook("ShopBuys"));
                var ui = Game.TypeOf("GameUI");
                var snapshot = Game.TypeOf("GameSnapshot");
                harmony.Patch(Game.Method(ui, "Render", snapshot, typeof(ulong), typeof(bool)),
                    prefix: Hook("CorrectSnapshot"), postfix: Hook("RefreshHeader"));
                harmony.Patch(Game.Method(ui, "SetTopBar", snapshot, typeof(bool)), postfix: Hook("RefreshHeader"));
                active = this;
                usable = true;
                Logger.LogInfo("Endless Combat ready in the offline solo lobby.");
            }
            catch (Exception error)
            {
                if (harmony != null) harmony.UnpatchSelf();
                Logger.LogError(error);
            }
        }

        private void Patch(MethodInfo target, string hook)
        {
            var method = Hook(hook);
            method.priority = Priority.First;
            harmony.Patch(target, prefix: method);
        }

        private static HarmonyMethod Hook(string name)
        {
            return new HarmonyMethod(typeof(Gauntlet).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        }

        private bool Playing()
        {
            return armed && step > 0 && game != null && ReferenceEquals(Game.Read(game, "server"), server) &&
                Game.Text(server, "phase") != "Lobby" && Game.Text(server, "phase") != "GameOver" &&
                Game.OwnPlayer(game, server) != null;
        }

        private static void ShopBuys(object __0, ref bool __result)
        {
            var mod = active;
            if (mod != null && mod.step == 6 && Game.Id(__0) == ShopId && mod.Playing()) __result = true;
        }

        private static void RefreshHeader(object __instance)
        {
            var mod = active;
            if (mod == null || !mod.Playing()) return;
            var nameLabel = Game.Read(__instance, "levelTitle") as Text;
            var infoLabel = Game.Read(__instance, "levelSubtitle") as Text;
            var level = mod.current.Level;
            string subtitle = Game.Text(level, "subtitle");
            if (nameLabel != null)
                nameLabel.text = Game.Text(level, "title") + (string.IsNullOrEmpty(subtitle) ? "" : "「" + subtitle + "」");
            if (infoLabel != null)
                infoLabel.text = "第 " + mod.depth + " 層｜" + mod.StageName();
        }

        private static void CorrectSnapshot(object __0)
        {
            var mod = active;
            if (__0 == null || mod == null || !mod.Playing() || Game.Text(__0, "phase") == "Lobby") return;
            var level = mod.current.Level;
            Game.Write(__0, "levelId", Game.Id(level));
            Game.Write(__0, "levelTitle", Game.Text(level, "title"));
            Game.Write(__0, "levelSubtitle", Game.Text(level, "subtitle"));
            Game.Write(__0, "depth", mod.depth);
            Game.Write(__0, "levelCount", mod.depth);
            Game.Write(__0, "title", mod.StageName());
        }

        private void Update()
        {
            if (!usable) return;
            if (game == null) game = FindFirstObjectByType(Game.TypeOf("BackroomsGame"));
            if (!armed) return;
            if (game == null || !Game.Guest(game) || !ReferenceEquals(Game.Read(game, "server"), server) ||
                (step > 0 && Game.Text(server, "phase") == "Lobby"))
                Reset();
        }

        private bool Lobby(object host)
        {
            if (game == null || !Game.Guest(game) || Game.Text(host, "phase") != "Lobby") return false;
            var net = Game.Read(game, "net");
            var local = Game.Read(net, "LocalClientId");
            var peers = Game.Each(Game.Read(net, "ConnectedClientsIds")).ToArray();
            var players = Game.Each(Game.Read(host, "players")).ToArray();
            return local != null && Game.Yes(net, "IsHost") && peers.Length == 1 && Equals(peers[0], local) &&
                players.Length == 1 && Equals(Game.Read(players[0], "id"), local);
        }

        private void OnGUI()
        {
            if (!usable || game == null) return;
            var host = Game.Read(game, "server");
            bool lobby = Lobby(host);
            if (!lobby && !armed) return;
            if (font == null)
            {
                font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft JhengHei", "Segoe UI" }, 16);
                button = new GUIStyle(GUI.skin.button) { font = font, fontSize = 16, fontStyle = FontStyle.Bold };
                button.normal.textColor = new Color(.97f,.85f,.57f);
                badge = new GUIStyle(GUI.skin.box) { font = font, fontSize = 15, alignment = TextAnchor.MiddleCenter };
                badge.normal.textColor = new Color(.97f,.85f,.57f);
            }
            float width = 162;
            var area = new Rect(Mathf.Max(4, Screen.width * .448f - width - 10), 8, width, 32);
            if (lobby)
            {
                if (GUI.Button(area, armed ? "無限戰鬥  已選" : "無限戰鬥", button))
                {
                    if (armed) Reset();
                    else Arm(host);
                }
                if (notice != null) GUI.Box(new Rect(Mathf.Max(4, area.x - 100), 46, 270, 26), notice, badge);
            }
            else if (step > 0 && Game.Text(host, "phase") != "GameOver")
            {
                GUI.Box(area, "戰鬥塔  " + depth + " 層 · " + step + "/" + (depth % 2 == 0 ? 7 : 6), badge);
            }
        }

        private void Arm(object host)
        {
            try
            {
                ReadContent();
                if (pool.Length == 0) throw new InvalidOperationException("找不到有可用小怪的樓層。");
                server = host;
                armed = true;
                notice = "選好角色後，照常按開始冒險";
            }
            catch (Exception error) { notice = "無限戰鬥資料讀取失敗"; Logger.LogError(error); }
        }

        private void Reset()
        {
            server = null;
            current = null;
            notice = null;
            armed = busy = rewardTaken = false;
            depth = step = 0;
        }

        private void ReadContent()
        {
            var content = Game.TypeOf("GameContent");
            pool = Game.Each(Game.Read(content, "Levels")).Select(level =>
            {
                var foes = Game.Each(Game.Read(level, "enemies")).Concat(
                    Game.Each(Game.Read(level, "encounters")).SelectMany(row => Game.Each(Game.Read(row, "enemies")))
                        .OfType<string>().Select(id => enemyLookup.Invoke(null, new object[] { id })).Where(foe => foe != null))
                    .Where(foe => !string.IsNullOrEmpty(Game.Id(foe))).GroupBy(Game.Id).Select(kind => kind.First()).ToArray();
                return new Floor
                {
                    Level = level,
                    Mobs = foes.Where(foe => !Game.Yes(foe, "boss")).ToArray(),
                    Bosses = foes.Where(foe => Game.Yes(foe, "boss")).ToArray()
                };
            }).Where(floor => floor.Mobs.Length > 0).ToArray();
            var bosses = pool.SelectMany(floor => floor.Bosses).Select(foe => Game.Number(foe, "hp")).OrderBy(hp => hp).ToArray();
            bossHealth = bosses.Length == 0 ? 26 : Math.Max(18, bosses[bosses.Length / 2]);
            supplies = Game.Each(Game.Read(Game.TypeOf("Items"), "All")).Where(item =>
                !Game.Yes(item, "personal") && !Game.Yes(item, "locked") && Game.Number(item, "price") > 0 &&
                (Game.Text(item, "slot") == "Weapon" || Game.Text(item, "slot") == "Ammo" ||
                 Game.Number(item, "heal") > 0 || Game.Number(item, "calm") > 0 ||
                 Game.Number(item, "food") > 0 || Game.Number(item, "water") > 0)).ToArray();
        }

        private bool Live(object instance)
        {
            return armed && !busy && game != null && ReferenceEquals(server, instance) &&
                Game.Text(server, "phase") != "GameOver" && Game.OwnPlayer(game, server) != null;
        }

        private static bool Entering(object __instance)
        {
            var mod = active;
            if (mod == null || !mod.Live(__instance)) return true;
            if (mod.step == 0) mod.Advance();
            return false;
        }

        private static bool FinishStep(object __instance)
        {
            var mod = active;
            if (mod == null || !mod.Live(__instance) || mod.step == 0) return true;
            mod.Advance();
            return false;
        }

        private static bool BattleEnded(object __instance, bool __0)
        {
            var mod = active;
            if (__0 || mod == null || !mod.Live(__instance)) return true;
            // A retreat would otherwise count as clearing this wave.
            mod.end.Invoke(__instance, new object[] { false, "無限戰鬥結束" });
            return false;
        }

        private void Advance()
        {
            busy = true;
            try
            {
                if (step > 0) Game.Write(server, "nodesCleared", Game.Number(server, "nodesCleared") + 1);
                if (depth == 0 || step >= (depth % 2 == 0 ? 7 : 6))
                {
                    if (depth > 0)
                    {
                        var ground = Game.Read(server, "ground") as IList;
                        int leftBehind = ground == null ? 0 : ground.Count;
                        if (ground != null) ground.Clear();
                        var combatDrops = Game.Read(server, "droppedInCombat") as IDictionary;
                        if (combatDrops != null) combatDrops.Clear();
                        if (leftBehind > 0) Say("離開樓層時，地上的 " + leftBehind + " 件物品已留在原地。");
                        Logger.LogInfo("Left " + leftBehind + " items on depth " + depth + ".");
                    }
                    depth++;
                    step = 0;
                    var choices = pool.Where(floor => !ReferenceEquals(floor, current)).ToArray();
                    current = Pick(choices.Length == 0 ? pool : choices);
                    Game.Write(server, "levelsVisited", depth);
                    Game.Write(server, "level", current.Level);
                    Game.Write(server, "levelState", "");
                    backdrop.Invoke(server, new object[] { Game.Text(current.Level, "backdrop") });
                    Say("無限戰鬥　第 " + depth + " 層 · " + Game.Text(current.Level, "title"));
                }
                step++;
                rewardTaken = false;
                Say(StageName());
                Game.Write(server, "currentEvent", null);
                if (step <= 5) StartFight();
                else if (step == 6) shop.Invoke(server, new[] { MakeShop() });
                else encounter.Invoke(server, new[] { MakeRecovery(), (object)false });
                Game.Write(server, "title", StageName());
                publish.Invoke(game, null);
                Logger.LogInfo("Depth " + depth + ", step " + step + ", " + Game.Id(current.Level) + ": " + StageName());
            }
            catch (Exception error)
            {
                Logger.LogError(error);
                end.Invoke(server, new object[] { false, "無限戰鬥無法載入下一關" });
            }
            finally { busy = false; }
        }

        private string StageName()
        {
            if (step <= 4) return "第 " + step + " 波 · 樓層遭遇";
            if (step == 5) return current.Bosses.Length == 0 ? "頭目戰 · 精英替代" : "頭目戰";
            return step == 6 ? "商店" : "補給站 · 三選一";
        }

        private T Pick<T>(T[] choices) { return choices[random.Next(choices.Length)]; }
        private void Say(string text) { log.Invoke(server, new object[] { text }); }

        private void StartFight()
        {
            bool substitute = step == 5 && current.Bosses.Length == 0;
            var foes = new List<object>();
            foes.Add(step == 5 && !substitute ? Pick(current.Bosses) : Pick(current.Mobs));
            if (step <= 4 && (step == 4 || (depth >= 3 && step == 3))) foes.Add(Pick(current.Mobs));
            var map = (IDictionary)Game.Read(Game.TypeOf("GameContent"), "enemies");
            var original = new Dictionary<string, object>();
            try
            {
                foreach (var foe in foes.GroupBy(Game.Id).Select(group => group.First()))
                {
                    string id = Game.Id(foe);
                    original.Add(id, map[id]);
                    var clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(foe, null);
                    Game.Write(clone, "noEscape", true);
                    if (substitute)
                    {
                        Game.Write(clone, "name", "精英・" + Game.Text(foe, "name"));
                        Game.Write(clone, "hp", Math.Max(bossHealth, Game.Number(foe, "hp") * 2) + Math.Min(depth, 60));
                        Increase(clone, "armorClass", 3);
                        Increase(clone, "hit", 2);
                        Increase(clone, "damage", 3);
                        Increase(clone, "coinsMax", 5);
                        Increase(clone, "coinsMin", 3);
                    }
                    int escalation = Math.Min(200, (depth - 1) / 3);
                    if (escalation > 0)
                    {
                        Increase(clone, "hp", escalation * (step == 5 ? 5 : 2));
                        Increase(clone, "damage", escalation / 4);
                        Increase(clone, "armorClass", escalation / 6);
                    }
                    map[id] = clone;
                }
                combat.Invoke(server, new object[] { foes.Select(Game.Id).ToArray(), null, StageName(), null });
            }
            finally
            {
                foreach (var pair in original)
                    if (pair.Value == null) map.Remove(pair.Key);
                    else map[pair.Key] = pair.Value;
            }
        }

        private static void Increase(object target, string field, int amount)
        {
            Game.Write(target, field, Game.Number(target, field) + amount);
        }

        private object MakeShop()
        {
            var local = Game.Each(Game.Read(current.Level, "shops")).ToArray();
            var picked = local.Length == 0 ? null : Pick(local);
            var store = Activator.CreateInstance(Game.TypeOf("ShopDef"), true);
            Game.Write(store, "id", ShopId);
            Game.Write(store, "name", "戰鬥補給商店");
            Game.Write(store, "text", "補足消耗品和裝備後，離開商店即可繼續挑戰。");
            Game.Write(store, "backdrop", Game.Text(current.Level, "backdrop"));
            var nativeStock = Game.Each(Game.Read(picked, "fixedStock")).Concat(Game.Each(Game.Read(picked, "randomStock"))).OfType<string>();
            var guaranteed = new[] { "heal", "calm", "food", "water" }.Select(stat =>
                supplies.Where(item => Game.Number(item, stat) > 0).OrderBy(item => Game.Number(item, "price")).FirstOrDefault())
                .Where(item => item != null).Select(Game.Id);
            var extra = supplies.OrderBy(item => random.Next()).Take(12).Select(Game.Id);
            Game.Write(store, "fixedStock", guaranteed.Concat(nativeStock).Concat(extra).Distinct().Take(14).ToArray());
            return store;
        }

        private static object MakeRecovery()
        {
            string[] labels = { "完全恢復並移除負面狀態", "修好所有武器", "角色升 3 級" };
            string[] outcomes = { "生命、理智與生存狀態已恢復。", "背包和裝備欄裡的武器已修復。", "已獲得相當於三級的經驗與升級點數。" };
            var ev = Activator.CreateInstance(Game.TypeOf("EventDef"), true);
            Game.Write(ev, "id", "endless_combat_recovery");
            Game.Write(ev, "title", "補給站");
            Game.Write(ev, "text", "這是偶數層的補給站。三項補給只能選一項。");
            var type = Game.TypeOf("EventOption");
            var options = Array.CreateInstance(type, labels.Length);
            for (int i = 0; i < labels.Length; i++)
            {
                var option = Activator.CreateInstance(type, true);
                var result = Activator.CreateInstance(Game.TypeOf("Outcome"), true);
                Game.Write(option, "text", labels[i]);
                Game.Write(result, "learn", RewardPrefix + i);
                Game.Write(result, "text", outcomes[i]);
                Game.Write(option, "success", result);
                options.SetValue(option, i);
            }
            Game.Write(ev, "options", options);
            return ev;
        }

        private static bool Reward(object __instance, string __0)
        {
            var mod = active;
            if (mod == null || mod.step != 7 || __0 == null ||
                !__0.StartsWith(RewardPrefix, StringComparison.Ordinal) || !mod.Live(__instance)) return true;
            if (!mod.rewardTaken)
            {
                mod.GiveReward(__0.Substring(RewardPrefix.Length));
                mod.rewardTaken = true;
            }
            return false;
        }

        private void GiveReward(string reward)
        {
            var player = Game.OwnPlayer(game, server);
            if (reward == "0")
            {
                foreach (string id in Game.Each(Game.Read(player, "traits")).OfType<string>().ToArray())
                    if (Equals(harm.Invoke(null, new object[] { id }), true))
                        remove.Invoke(server, new[] { player, (object)id });
                sync.Invoke(server, new[] { player });
                Game.Write(player, "hp", Game.Number(player, "MaxHpNow"));
                Game.Write(player, "sanity", Game.Number(player, "MaxSanityNow"));
                Game.Write(player, "hunger", 25);
                Game.Write(player, "thirst", 25);
                Game.Write(player, "bleedTurns", 0);
                Game.Write(player, "stunned", false);
                Game.Write(player, "stunText", null);
            }
            else if (reward == "1")
            {
                foreach (var item in Game.Each(Game.Read(player, "equipment")).Concat(Game.Each(Game.Read(player, "inventory"))).Distinct())
                {
                    var def = itemLookup.Invoke(null, new object[] { Game.Id(item) });
                    int durability = Game.Number(def, "durability");
                    if (Game.Text(def, "slot") == "Weapon" && durability > 0) Game.Write(item, "uses", durability);
                }
            }
            else if (reward == "2")
            {
                int level = Game.Number(player, "level");
                int amount = 0;
                for (int i = 0; i < 3; i++) amount += (int)xpNeeded.Invoke(null, new object[] { level + i });
                xp.Invoke(server, new[] { player, (object)amount });
            }
            Logger.LogInfo("Recovery choice " + reward + " at depth " + depth);
        }

        private void OnDestroy()
        {
            if (active == this)
            {
                active = null;
                harmony.UnpatchSelf();
            }
            if (font != null) Destroy(font);
        }
    }
}

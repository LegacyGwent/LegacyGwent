using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Cynthia.Card;
using Cynthia.Card.AI;
using Cynthia.Card.Common.Models.Localization;
using Cynthia.Card.Server.Services.GwentGameService;
using Newtonsoft.Json;
using Xunit;

namespace Cynthia.Card.Server.Tests
{
    public class DiyAiCardPoolTests
    {
        [Theory]
        [InlineData("en")]
        [InlineData("pl")]
        [InlineData("ru")]
        public void EveryCardWithRulesHasALocalizedDescription(string language)
        {
            var locale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile($"src/Cynthia.Card/src/Cynthia.Card.Server/Locales/{language}.json")));
            foreach (var card in GwentMap.CardMap.Values.Where(card => !string.IsNullOrWhiteSpace(card.Info)))
            {
                Assert.True(locale.CardLocales.TryGetValue(card.CardId, out var text)
                    && !string.IsNullOrWhiteSpace(text.Name) && !string.IsNullOrWhiteSpace(text.Info),
                    $"{language} is missing the name or rules for {card.CardId} ({card.Name})");
            }
        }

        [Fact]
        public void OctoberTwentyFourthBatchAppendsQueenAndPromotesPlumardWithoutChangingHistory()
        {
            Assert.Equal(new Version(1, 0, 0, 214), GwentMap.CardMapVersion);
            Assert.Equal("70213", GwentMap.CardMap.Keys.Last());
            var queen = GwentMap.CardMap[CardId.KikimoreQueen];
            Assert.Equal("齐齐摩女王", queen.Name);
            Assert.Equal(8, queen.Strength);
            Assert.Equal(Group.Gold, queen.Group);
            Assert.Equal(Faction.Monsters, queen.Faction);
            Assert.Equal(new[] { Categorie.Insectoid }, queen.Categories);
            Assert.True(queen.IsCountdown);
            Assert.Equal(2, queen.Countdown);
            Assert.Equal("d19130000", queen.CardArtsId);
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.KikimoreQueen));
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.Plumard));
            Assert.Equal(Group.Copper, GwentMap.CardMap[CardId.Plumard].Group);
            Assert.False(GwentMap.CardMap[CardId.Plumard].IsDerive);
            Assert.Equal(Faction.ScoiaTael, GwentMap.CardMap[CardId.Filavandrel].Faction);
            Assert.DoesNotContain("（", GwentMap.CardMap[CardId.FeastOfBlood].Info);
            Assert.DoesNotContain("）", GwentMap.CardMap[CardId.FeastOfBlood].Info);
            var ids = new[] { CardId.XavierMoran, CardId.BowDryad, CardId.GezrasOfLeyda,
                CardId.Garkain, CardId.FeastOfBlood, CardId.Plumard, CardId.KikimoreQueen };
            var roots = new[] {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales" };
            foreach (var language in new[] { "cn", "en", "pl", "ru" })
            {
                var locales = roots.Select(root => JsonConvert.DeserializeObject<GameLocale>(
                    File.ReadAllText(FindRepositoryFile(root + "/" + language + ".json")))).ToArray();
                foreach (var id in ids)
                {
                    Assert.All(locales.Skip(1), locale =>
                    {
                        Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                        Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    });
                    if (language == "cn") Assert.Equal(GwentMap.CardMap[id].Info, locales[0].CardLocales[id].Info);
                }
            }
        }

        [Fact]
        public void OctoberTwelfthBatchPreservesIdentityAndRestoresOnlyCultist()
        {
            Assert.Equal(new Version(1, 0, 0, 214), GwentMap.CardMapVersion);
            Assert.Equal(10, GwentMap.CardMap[CardId.Artis].Strength);
            Assert.Equal(8, GwentMap.CardMap[CardId.ImmortalCavalry].Strength);
            var cultist = GwentMap.CardMap[CardId.CultistOblation];
            Assert.Equal("斯瓦勃洛邪教徒", cultist.Name);
            Assert.Equal(9, cultist.Strength); Assert.Equal(Group.Copper, cultist.Group);
            Assert.Equal(new[] { Categorie.Cultist }, cultist.Categories);
            Assert.False(cultist.IsDerive); Assert.False(cultist.IsCountdown);
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.CultistOblation));
            Assert.DoesNotContain(CardId.CultistOblation, DiyAiCardPool.RetiredCardIds);
            Assert.Contains(Categorie.Token, GwentMap.CardMap["65004"].Categories);
            Assert.True(GwentMap.CardMap["65004"].IsDerive);
            Assert.False(DiyAiCardPool.IsUserDeckCard("65004"));
            Assert.Equal("使1个友军单位获得坚韧。操控。", GwentMap.CardMap["34018"].Info);
            Assert.All(GwentMap.CardMap.Values, card => Assert.DoesNotContain("友方单位", card.Info));
            var changedIds = new[] { "33023", "34018", "43002", "43009", "44008", "65004", "70089", "70090", "70101", "70112", "70171", "70200", "70206" };
            foreach (var root in new[] {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales" })
            {
                var locale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(FindRepositoryFile(root + "/cn.json")));
                foreach (var id in changedIds)
                {
                    Assert.Equal(GwentMap.CardMap[id].Info, locale.CardLocales[id].Info);
                    Assert.Equal(GwentMap.CardMap[id].Name, locale.CardLocales[id].Name);
                }
            }
        }

        [Fact]
        public void OctoberSeventhBatchPreservesIdentityAndMatchesAllLocaleSurfaces()
        {
            Assert.Equal(new Version(1, 0, 0, 214), GwentMap.CardMapVersion);
            Assert.Equal(7, GwentMap.CardMap[CardId.Brehen].Strength);
            Assert.True(GwentMap.CardMap[CardId.Egmond].IsCountdown);
            Assert.Equal(2, GwentMap.CardMap[CardId.Egmond].Countdown);
            var ids = new[] { "70194", "70200", "70208", "70209", "43002" };
            var roots = new[] {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            foreach (var language in new[] { "cn", "en", "pl", "ru" })
            {
                var locales = roots.Select(root => JsonConvert.DeserializeObject<GameLocale>(
                    File.ReadAllText(FindRepositoryFile(root + "/" + language + ".json")))).ToArray();
                foreach (var id in ids)
                {
                    Assert.True(DiyAiCardPool.IsUserDeckCard(id));
                    Assert.False(GwentMap.CardMap[id].IsDerive);
                    Assert.Equal(locales[0].CardLocales[id].Info, locales[1].CardLocales[id].Info);
                    Assert.Equal(locales[0].CardLocales[id].Info, locales[2].CardLocales[id].Info);
                    if (language == "cn") Assert.Equal(GwentMap.CardMap[id].Info, locales[0].CardLocales[id].Info);
                }
            }
        }

        [Fact]
        public void ResetPoolRetiresOnlyDiyCardsAndPreservesSystemCards()
        {
            Assert.Equal(36, DiyAiCardPool.RetiredCardIds.Count);
            Assert.Equal(10, DiyAiCardPool.SystemCardIds.Count);
            Assert.Empty(DiyAiCardPool.RetiredCardIds.Intersect(DiyAiCardPool.SystemCardIds));
            Assert.DoesNotContain("70041", DiyAiCardPool.RetiredCardIds);
            Assert.DoesNotContain("70042", DiyAiCardPool.RetiredCardIds);
            Assert.DoesNotContain(CardId.Quen, DiyAiCardPool.RetiredCardIds);
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.Quen));
            Assert.DoesNotContain(CardId.Draug, DiyAiCardPool.RetiredCardIds);
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.Draug));
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.NorthernRealmsDraug));
            Assert.DoesNotContain(CardId.Crow, DiyAiCardPool.RetiredCardIds);
            Assert.False(DiyAiCardPool.IsUserDeckCard(CardId.Crow));
            Assert.DoesNotContain(CardId.SvalblodPriest, DiyAiCardPool.RetiredCardIds);
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.SvalblodPriest));

            Assert.All(
                DiyAiCardPool.RetiredCardIds,
                cardId => Assert.True(GwentMap.CardMap[cardId].IsDerive));
            Assert.All(
                DiyAiCardPool.SystemCardIds,
                cardId => Assert.True(GwentMap.CardMap.ContainsKey(cardId)));
            Assert.DoesNotContain(
                GwentMap.CardMap.Values.SelectMany(card => card.LinkedCards ?? Enumerable.Empty<string>()),
                DiyAiCardPool.RetiredCardIds.Contains);
        }

        [Fact]
        public void CardMapOrdinalOrderRemainsHistoricalDecodeCompatible()
        {
            Assert.Equal(new Version(1, 0, 0, 214), GwentMap.CardMapVersion);
            Assert.Equal(738, GwentMap.CardMap.Count);

            var historicalIds = string.Join(",", GwentMap.CardMap.Keys.Take(709));
            var historicalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(historicalIds)))
                .ToLowerInvariant();

            Assert.Equal(
                "1d92e39fd29ffd178e2998d5c9bc761cebd37bf5c3adee040505840d9fab84a9",
                historicalHash);
            Assert.Equal(
                new[] { "34034", "34035", "34036", "64035", "64036", "64037", "70191", "70192", "70193", "70194", "70195", "70196", "70197", "70198", "70199", "70200", "70201", "70202", "70203", "70204", "70205", "70206", "70207", "70208", "70209", "70210", "70211", "70212", "70213" },
                GwentMap.CardMap.Keys.Skip(709));
        }

        [Fact]
        public void SeptemberTwentyFourthBatchMatchesPoolMetadataEffectsAndLocales()
        {
            foreach (var id in new[] { "70015", "70171" })
            {
                Assert.DoesNotContain(id, DiyAiCardPool.RetiredCardIds);
                Assert.True(DiyAiCardPool.IsUserDeckCard(id));
                Assert.False(GwentMap.CardMap[id].IsDerive);
            }

            var newIds = new[]
            {
                CardId.VlodimirVonEverec, CardId.OphelieVanMoorlehem,
                CardId.SkjordalDrummond, CardId.GezrasOfLeyda, CardId.Gaetan,
                CardId.Brehen, CardId.CatSchoolWitcherThug, CardId.CatSchoolWitcher
            };
            Assert.All(newIds, id =>
            {
                Assert.True(DiyAiCardPool.IsUserDeckCard(id));
                Assert.False(GwentMap.CardMap[id].IsDerive);
            });

            Assert.Equal(3, GwentMap.CardMap[CardId.Bronibor].Strength);
            Assert.Equal(Faction.Neutral, GwentMap.CardMap[CardId.VlodimirVonEverec].Faction);
            Assert.Equal(2, GwentMap.CardMap[CardId.VlodimirVonEverec].Strength);
            Assert.Equal("欧菲丽·凡·莫拉汉姆", GwentMap.CardMap[CardId.OphelieVanMoorlehem].Name);
            Assert.Equal("史裘达尔·德拉蒙", GwentMap.CardMap[CardId.SkjordalDrummond].Name);
            Assert.Equal(new[] { Categorie.Witcher, Categorie.Elf }, GwentMap.CardMap[CardId.GezrasOfLeyda].Categories);
            Assert.Equal(Group.Gold, GwentMap.CardMap[CardId.GezrasOfLeyda].Group);
            Assert.Equal(Group.Silver, GwentMap.CardMap[CardId.Gaetan].Group);
            Assert.Equal(Group.Silver, GwentMap.CardMap[CardId.Brehen].Group);
            Assert.Equal(Group.Copper, GwentMap.CardMap[CardId.CatSchoolWitcherThug].Group);
            Assert.Equal(1, GwentMap.CardMap[CardId.CatSchoolWitcherThug].Strength);
            Assert.Equal(Group.Copper, GwentMap.CardMap[CardId.CatSchoolWitcher].Group);

            var dataService = new GwentCardDataService();
            Assert.Equal(typeof(VlodimirVonEverec), dataService.GetType(CardId.VlodimirVonEverec));
            Assert.Equal(typeof(OphelieVanMoorlehem), dataService.GetType(CardId.OphelieVanMoorlehem));
            Assert.Equal(typeof(SkjordalDrummond), dataService.GetType(CardId.SkjordalDrummond));
            Assert.Equal(typeof(GezrasOfLeyda), dataService.GetType(CardId.GezrasOfLeyda));
            Assert.Equal(typeof(Gaetan), dataService.GetType(CardId.Gaetan));
            Assert.Equal(typeof(Brehen), dataService.GetType(CardId.Brehen));
            Assert.Equal(typeof(CatSchoolWitcherThug), dataService.GetType(CardId.CatSchoolWitcherThug));
            Assert.Equal(typeof(CatSchoolWitcher), dataService.GetType(CardId.CatSchoolWitcher));

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(newIds, id => Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                }));
            });

            var chinese = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile("src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));
            Assert.All(newIds, id =>
            {
                Assert.Equal(GwentMap.CardMap[id].Name, chinese.CardLocales[id].Name);
                Assert.Equal(GwentMap.CardMap[id].Info, chinese.CardLocales[id].Info);
            });
        }

        [Fact]
        public void SeptemberTwentyNinthCardChangesMatchMetadataAndLocales()
        {
            Assert.Equal(5, GwentMap.CardMap[CardId.OphelieVanMoorlehem].Strength);
            Assert.Equal("欧菲丽·凡·莫拉汉姆", GwentMap.CardMap[CardId.OphelieVanMoorlehem].Name);
            Assert.Equal("在己方回合中，被隐匿时获得4点增益，随后揭示自身。免疫。",
                GwentMap.CardMap[CardId.VanMoorlehemServant].Info);
            Assert.Equal("对同排其它友军单位造成1点伤害。若对方同排单位总数低于自身基础战力，使对方同排所有单位受到差值的伤害。所在排每有2个其它单位便额外提高1点伤害。",
                GwentMap.CardMap[CardId.Brehen].Info);

            var ids = new[] { CardId.VanMoorlehemServant, CardId.Brehen };
            var roots = new[] {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            foreach (var language in new[] { "cn", "en", "pl", "ru" })
            {
                var locales = roots.Select(root => JsonConvert.DeserializeObject<GameLocale>(
                    File.ReadAllText(FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                foreach (var id in ids)
                {
                    Assert.All(locales.Skip(1), locale =>
                        Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info));
                    if (language == "cn")
                        Assert.Equal(GwentMap.CardMap[id].Info, locales[0].CardLocales[id].Info);
                }
            }
        }

        [Fact]
        public void SeptemberTwentySeventhBatchMatchesMetadataAndLocales()
        {
            var arts = new Dictionary<string, string> {
                ["70191"] = "203195", ["70199"] = "202438", ["70202"] = "202446",
                ["70200"] = "202648", ["70203"] = "202516", ["70195"] = "202319"
            };
            foreach (var art in arts) Assert.Equal(art.Value, GwentMap.CardMap[art.Key].CardArtsId);
            Assert.Contains(Categorie.Cultist, GwentMap.CardMap["70013"].Categories);
            Assert.DoesNotContain(Categorie.Support, GwentMap.CardMap["70013"].Categories);
            var card = GwentMap.CardMap[CardId.RaffardsVengeance];
            Assert.Equal(9, card.Strength);
            Assert.Equal(Group.Silver, card.Group);
            Assert.Equal(Faction.NorthernRealms, card.Faction);
            Assert.Equal(new[] { Categorie.Machine }, card.Categories);
            Assert.Equal("203050", card.CardArtsId);
            Assert.Equal("拉法达的复仇", card.Name);
            Assert.Equal("每4回合结束时，造成10点伤害。同排每有1个“法师”单位，伤害提高1点。驱动：减少1次回合计数。", card.Info);
            const string assets = "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets";
            foreach (var artId in arts.Values.Append("203050"))
            {
                foreach (var pair in new[] { (Folder: "Cards", Suffix: "", Group: "Default Local Group"),
                    (Folder: "Miniatures", Suffix: "_slot", Group: "Miniatures") })
                {
                    var path = $"{assets}/Addressables/{pair.Folder}/{artId}{pair.Suffix}.png";
                    Assert.True(File.Exists(FindRepositoryFile(path)));
                    var meta = File.ReadAllText(FindRepositoryFile(path + ".meta"));
                    var guid = Regex.Match(meta, @"(?m)^guid: ([a-f0-9]+)").Groups[1].Value;
                    Assert.Equal(32, guid.Length);
                    var group = File.ReadAllText(FindRepositoryFile($"{assets}/AddressableAssetsData/AssetGroups/{pair.Group}.asset"));
                    Assert.Matches($@"m_GUID: {guid}\r?\n\s+m_Address: {artId}{pair.Suffix}(?:\r?\n)", group);
                }
            }
            Assert.True(card.IsCountdown);
            Assert.Equal(4, card.Countdown);
            Assert.False(card.IsDerive);
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.RaffardsVengeance));
            Assert.Equal(typeof(RaffardsVengeance), new GwentCardDataService().GetType(CardId.RaffardsVengeance));
            foreach (var language in new[] { "cn", "en", "pl", "ru" })
            {
                var entries = new[] {
                    "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                    "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                    "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
                }.Select(root => JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                    FindRepositoryFile($"{root}/{language}.json"))).CardLocales[CardId.RaffardsVengeance]).ToArray();
                Assert.All(entries.Skip(1), entry => Assert.Equal(entries[0].Info, entry.Info));
                if (language == "cn") Assert.Equal(card.Info, entries[0].Info);
            }
        }

        [Fact]
        public void SeptemberTwentyFifthBatchMatchesCardDescriptionsAndLocales()
        {
            var descriptions = new Dictionary<string, string>
            {
                [CardId.Bronibor] = "生成1个“可怜的步兵”。随后使己方单排所有“士兵”单位获得1点护甲，对1个敌军单位造成等同于该排士兵总数的伤害。",
                [CardId.CatSchoolWitcherThug] = "将2个敌军单位移至其所在半场的同排。若对方同排单位总数高于自身基础战力，造成差值的伤害，重复1次。",
                [CardId.GezrasOfLeyda] = "使同排单位免疫来自灾厄的伤害。将最多8个友军“猎魔人”和“精灵”单位移至此排，对1个敌军单位造成等同于其溢出移动次数的削弱。",
                [CardId.DwarvenChariot] = "将2个友军单位移至同排，自身移动后使所在排1个最弱单位获得2点增益。",
                [CardId.VlodimirVonEverec] = "从牌组打出1张铜色/银色“猎魔人”单位牌。使己方打出的“刚特·欧迪姆”至多猜测3次。"
            };
            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            foreach (var language in new[] { "cn", "en", "pl", "ru" })
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                foreach (var id in descriptions.Keys)
                {
                    Assert.All(locales.Skip(1), locale =>
                        Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info));
                    if (language == "cn")
                    {
                        Assert.Equal(descriptions[id], GwentMap.CardMap[id].Info);
                        Assert.Equal(descriptions[id], locales[0].CardLocales[id].Info);
                    }
                }
            }
        }

        [Fact]
        public void SeptemberTwentiethFirstBatchMatchesMetadataLocalesAndTerminology()
        {
            Assert.Equal(5, GwentMap.CardMap[CardId.TrissMerigold].Strength);
            Assert.Equal(9, GwentMap.CardMap[CardId.CursedImmortals].Strength);
            Assert.Equal(7, GwentMap.CardMap[CardId.Meve].Strength);
            Assert.Equal(8, GwentMap.CardMap[CardId.CrowClanDruid].Strength);
            Assert.Equal(
                new[] { Categorie.Draconid, Categorie.Beast },
                GwentMap.CardMap[CardId.Hybrid].Categories);
            Assert.All(new[] { CardId.CrowClanDruid, CardId.SvalblodPriest }, id =>
            {
                Assert.True(GwentMap.CardMap[id].IsCountdown);
                Assert.Equal(2, GwentMap.CardMap[id].Countdown);
            });
            Assert.False(GwentMap.CardMap[CardId.SvalblodPriest].IsDerive);
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.SvalblodPriest));

            var expectedInfo = new Dictionary<string, string>
            {
                [CardId.TrissMerigold] = "造成10点伤害。",
                [CardId.AvallacHTheSage] = "检视对方牌组顶端3张不同品质的非间谍单位牌，生成其中1张的原始同名牌。",
                [CardId.UmaSCurese] = "根据最强单位所在排及战力奇偶，生成1个对应奇偶战力的起始牌组之外的非领袖金色单位。己方攻城/远程/近战排对应中立/怪兽/尼弗迦德，对方近战/远程/攻城排对应北方领域/松鼠党/史凯利格。",
                [CardId.Fiend] = "将1个友军“野兽”单位移至该排。",
                [CardId.Serrit] = "对1个敌军单位造成7点伤害，若目标处于锁定状态，则伤害翻倍。或将对方1张被揭示的单位牌战力降为1点。",
                [CardId.PhilippaEilhart] = "对敌军单位造成5、4、3、2、1点伤害，若目标处于锁定状态，则伤害翻倍。每次随机改变目标，无法对同一目标连续造成伤害。",
                ["70026"] = "每回合开始时，若领先，获得2点强化。遗愿：随机将牌组中1张品质最高的“猎魔人”单位牌置于牌组顶端。",
                [CardId.SvalblodFanatic] = "每回合结束时，随机对1个最弱敌军单位造成3点伤害，受到等同于其失去战力的伤害。",
                [CardId.CrowClanDruid] = "生成1只“乌鸦”。每2回合结束时，若同排有“乌鸦”，重复此能力。",
                [CardId.SvalblodPriest] = "相邻单位每受到2次伤害，强化自身1点。",
                [CardId.Crowmother] = "在己方其它排各生成1只“乌鸦”。生成与本次对局己方被摧毁数量相等的“乌鸦”，直至填满此排。",
                [CardId.CursedScroll] = "检视3张不同品质的牌，打出1张，丢弃其余2张。"
            };
            Assert.All(expectedInfo, pair => Assert.Equal(pair.Value, GwentMap.CardMap[pair.Key].Info));

            var data = new GwentCardDataService();
            Assert.Equal(typeof(Fiend), data.GetType(CardId.Fiend));
            Assert.Equal(typeof(AvallacHTheSage), data.GetType(CardId.AvallacHTheSage));
            Assert.Equal(typeof(SvalblodPriest), data.GetType(CardId.SvalblodPriest));

            Assert.All(GwentMap.CardMap.Values, card =>
            {
                Assert.DoesNotContain("初始牌组", card.Info ?? string.Empty);
                Assert.DoesNotContain("己方起始牌组", card.Info ?? string.Empty);
                Assert.DoesNotContain("己方同排", card.Info ?? string.Empty);
                Assert.DoesNotContain("平局不生效", card.Info ?? string.Empty);
            });

            var changedIds = new[]
            {
                "12007", "12029", "12030", "12032", "12039", "12041", "13023", "23020",
                "24002", "24028", "33012", "33016", "33019", "34022", "34034", "34035",
                "34036", "42010", "42013", "43019", "51003", "52013", "53018", "53021",
                "62012", "63018", "63020", "70026", "70046", "70062", "70070", "70072",
                "70103", "70113", "70134", "70135", "70159", "70166"
            };
            var roots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            foreach (var language in new[] { "cn", "en", "pl", "ru" })
            {
                var locales = roots.Select(root => JsonConvert.DeserializeObject<GameLocale>(
                    File.ReadAllText(FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id => Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                }));
                if (language == "cn")
                {
                    Assert.All(changedIds, id => Assert.Equal(
                        GwentMap.CardMap[id].Info,
                        locales[0].CardLocales[id].Info));
                    Assert.All(locales.SelectMany(locale => locale.CardLocales.Values), card =>
                    {
                        Assert.DoesNotContain("初始牌组", card.Info ?? string.Empty);
                        Assert.DoesNotContain("己方起始牌组", card.Info ?? string.Empty);
                        Assert.DoesNotContain("己方同排", card.Info ?? string.Empty);
                        Assert.DoesNotContain("平局不生效", card.Info ?? string.Empty);
                    });
                }
            }
        }

        [Fact]
        public void SeptemberSixteenthFirstBatchMatchesMetadataLocalesPoolAndSeasonResetPolicy()
        {
            var data = new GwentCardDataService();
            var draug = GwentMap.CardMap[CardId.Draug];
            Assert.Equal("战灵", draug.Name);
            Assert.Equal(Faction.Monsters, draug.Faction);
            Assert.Equal(
                GwentMap.CardMap[CardId.NorthernRealmsDraug].Info,
                draug.Info);
            Assert.Equal(typeof(Draug), data.GetType(CardId.Draug));
            Assert.DoesNotContain(CardId.Draug, DiyAiCardPool.RetiredCardIds);
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.Draug));
            Assert.False(draug.IsDerive);

            Assert.Equal(8, GwentMap.CardMap[CardId.CrowClanDruid].Strength);
            Assert.Contains("每2回合结束时", GwentMap.CardMap[CardId.CrowClanDruid].Info);
            Assert.Equal(
                new[] { Categorie.Beast, Categorie.Token },
                GwentMap.CardMap[CardId.Crow].Categories);
            Assert.Equal(
                "摧毁双方所有战力不高于3的单位。",
                GwentMap.CardMap[CardId.ArnjolfThePatricide].Info);
            Assert.Contains("失去2点增益", GwentMap.CardMap["70032"].Info);
            Assert.Contains("增益不足2点", GwentMap.CardMap["70032"].Info);
            Assert.Contains("牌组底端", GwentMap.CardMap[CardId.AxelThreeEyes].Info);

            var changedIds = new[]
            {
                CardId.Draug, "70032", CardId.ArnjolfThePatricide,
                CardId.CrowClanDruid, CardId.Crow, CardId.AxelThreeEyes
            };
            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            foreach (var language in new[] { "cn", "en", "pl", "ru" })
            {
                var locales = localeRoots.Select(root => JsonConvert.DeserializeObject<GameLocale>(
                    File.ReadAllText(FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id => Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                }));
            }

            var databaseSource = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card/src/Cynthia.Card.Server/Services/GwentGameService/GwentDatabaseService.cs"));
            var resetStart = databaseSource.IndexOf("public async Task ResetPlayerMMR", StringComparison.Ordinal);
            var resetEnd = databaseSource.IndexOf("public async Task ResetPlayerStreak", resetStart, StringComparison.Ordinal);
            var resetMethod = databaseSource.Substring(resetStart, resetEnd - resetStart);
            Assert.Contains(".Set(x => x.MMR, baseMMR)", resetMethod);
            Assert.DoesNotContain("HighestMMR", resetMethod);

            var resetScript = File.ReadAllText(FindRepositoryFile("deploy/diy-ai/reset-card-pool.js"));
            Assert.Contains("[22001, 22002]", resetScript);
            Assert.DoesNotContain("\"22002\": \"70197\"", resetScript);
        }

        [Fact]
        public void SeptemberFifteenthFirstBatchMatchesMetadataLocalesAndCardPool()
        {
            var data = new GwentCardDataService();
            var expected = new Dictionary<string, (int Strength, string Info)>
            {
                ["70032"] = (1, "将双方同排所有单位移至随机排，每移动一个单位，便失去2点增益。若增益不足2点，则停止移动剩余单位。若位于手牌、牌组：己方回合中，有铜色/银色单位被移动时获得1点增益。"),
                [CardId.CrowClanDruid] = (8, "生成1只“乌鸦”。每2回合结束时，若同排有“乌鸦”，重复此能力。"),
                [CardId.Crowmother] = (4, "在己方其它排各生成1只“乌鸦”。生成与本次对局己方被摧毁数量相等的“乌鸦”，直至填满此排。"),
                [CardId.VanMoorleheHunter] = (7, "使牌组中1个战力大于1的铜色单位受到其战力一半的伤害，并造成等同于其所失去战力的伤害。"),
                [CardId.PhilippevanMoorlehem] = (9, "使牌组中1个战力大于1的单位受到其战力一半的伤害，并造成等同于其所失去战力的伤害。"),
                [CardId.VincentvanMoorlehem] = (6, "检视对方牌组3张战力大于1的非间谍铜色/银色单位牌，选择1张使其战力降至1点，并造成等同于其所失去战力的伤害。")
            };
            Assert.Equal(Categorie.Relict, Assert.Single(GwentMap.CardMap[CardId.Miruna].Categories));
            Assert.Equal(4, GwentMap.CardMap[CardId.Crotch].Strength);
            Assert.Equal(7, GwentMap.CardMap[CardId.Protofleder].Strength);
            Assert.Equal(8, GwentMap.CardMap[CardId.ImmortalCavalry].Strength);
            Assert.All(expected, pair =>
            {
                Assert.Equal(pair.Value.Strength, GwentMap.CardMap[pair.Key].Strength);
                Assert.Equal(pair.Value.Info, GwentMap.CardMap[pair.Key].Info);
            });
            Assert.Equal(typeof(Gascon), data.GetType("70032"));
            Assert.Equal(typeof(CrowClanDruid), data.GetType(CardId.CrowClanDruid));
            Assert.Equal(typeof(Crowmother), data.GetType(CardId.Crowmother));
            Assert.Equal(typeof(VanMoorleheHunter), data.GetType(CardId.VanMoorleheHunter));
            Assert.Equal(typeof(PhilippevanMoorlehem), data.GetType(CardId.PhilippevanMoorlehem));
            Assert.Equal(typeof(VincentvanMoorlehem), data.GetType(CardId.VincentvanMoorlehem));
            Assert.True(GwentMap.CardMap[CardId.Crowmother].IsCountdown);
            Assert.Equal(0, GwentMap.CardMap[CardId.Crowmother].Countdown);

            var axel = GwentMap.CardMap[CardId.AxelThreeEyes];
            Assert.Equal("“三目者”艾克索", axel.Name);
            Assert.Equal(5, axel.Strength);
            Assert.Equal(Group.Silver, axel.Group);
            Assert.Equal(Faction.Skellige, axel.Faction);
            Assert.Equal(CardType.Unit, axel.CardType);
            Assert.Equal(new[] { Categorie.Druid }, axel.Categories);
            Assert.False(axel.IsDerive);
            Assert.False(axel.IsCountdown);
            Assert.Equal("202516", axel.CardArtsId);
            Assert.Equal(new[] { CardId.Crow, CardId.CrowSEye }, axel.LinkedCards);
            Assert.Equal(typeof(AxelThreeEyes), data.GetType(CardId.AxelThreeEyes));
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.AxelThreeEyes));

            var roots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            var changedIds = expected.Keys.Append(CardId.AxelThreeEyes).ToArray();
            var axelOptionKeys = new[]
            {
                "AxelThreeEyes_1_SpawnCrows",
                "AxelThreeEyes_2_CreateCrowEyes"
            };
            foreach (var language in new[] { "cn", "en", "pl", "ru" })
            {
                var locales = roots.Select(root => JsonConvert.DeserializeObject<GameLocale>(
                    File.ReadAllText(FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id =>
                {
                    Assert.All(locales, locale => Assert.True(locale.CardLocales.ContainsKey(id)));
                    Assert.All(locales.Skip(1), locale =>
                    {
                        Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                        Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                    });
                });
                Assert.All(axelOptionKeys, key =>
                {
                    Assert.All(locales, locale => Assert.True(locale.MenuLocales.ContainsKey(key)));
                    Assert.All(locales.Skip(1), locale =>
                        Assert.Equal(locales[0].MenuLocales[key], locale.MenuLocales[key]));
                });
                if (language == "cn")
                {
                    Assert.All(expected, pair => Assert.Equal(pair.Value.Info, locales[0].CardLocales[pair.Key].Info));
                    Assert.Equal(axel.Name, locales[0].CardLocales[CardId.AxelThreeEyes].Name);
                    Assert.Equal(axel.Info, locales[0].CardLocales[CardId.AxelThreeEyes].Info);
                    Assert.Equal("在每排生成1只“乌鸦”。", locales[0].MenuLocales[axelOptionKeys[0]]);
                    Assert.Equal("将2张“乌鸦眼”加入牌组底端，随后从牌组顶端打出1张“乌鸦眼”。", locales[0].MenuLocales[axelOptionKeys[1]]);
                }
            }

            var assets = "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets";
            var artPath = FindRepositoryFile($"{assets}/Addressables/Cards/d19860000.png");
            var artBytes = File.ReadAllBytes(artPath);
            Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, artBytes.Take(8));
            Assert.Equal(1024, ReadBigEndianInt32(artBytes, 16));
            Assert.Equal(1024, ReadBigEndianInt32(artBytes, 20));
            Assert.Contains("m_Address: d19860000", File.ReadAllText(FindRepositoryFile(
                $"{assets}/AddressableAssetsData/AssetGroups/Default Local Group.asset")));
            var artMeta = File.ReadAllText(FindRepositoryFile(
                $"{assets}/Addressables/Cards/d19860000.png.meta"));
            Assert.Contains("guid: 138376fe7320e1444a7a185ab98c87ca", artMeta);
            Assert.Contains("textureType: 8", artMeta);
            var listCardSource = File.ReadAllText(FindRepositoryFile(
                $"{assets}/Script/MathMenu/ListCardShowInfo.cs"));
            Assert.Contains("artid == \"d19860000\"", listCardSource);
            Assert.Contains("artid == \"d19860000\" ? 220", listCardSource);
        }

        [Fact]
        public void SeptemberFourteenthFirstBatchMatchesRulesMetadataAndLocales()
        {
            var expected = new[]
            {
                (Id: "70038", Strength: 1, Group: Group.Gold, Faction: Faction.Skellige, Effect: typeof(Sigvald), Info: "每回合结束时，复活此单位。每复活2次，获得1点强化。"),
                (Id: "43021", Strength: 0, Group: Group.Silver, Faction: Faction.NorthernRealms, Effect: typeof(VandergriftSBlade), Info: "造成10点伤害，若目标为铜色/银色“诅咒生物”单位，则将其摧毁，并放逐所摧毁的单位。"),
                (Id: "70178", Strength: 3, Group: Group.Silver, Faction: Faction.Skellige, Effect: typeof(Ulle), Info: "每回合开始时，复活此单位。每回合结束时，与敌方最弱单位对决，若存活，对自身造成1点削弱，并改变自身的锁定状态。"),
                (Id: "12030", Strength: 1, Group: Group.Gold, Faction: Faction.Neutral, Effect: typeof(AguaraTrueForm), Info: "生成1张起始牌组之外的铜色/银色“法术”牌。"),
                (Id: "70154", Strength: 9, Group: Group.Gold, Faction: Faction.Neutral, Effect: typeof(IrisShade), Info: "休战：回合结束时，为双方手牌各添加1张“爱丽丝的同伴”，一共可生效2次。使己方打出的“爱丽丝的同伴”可以选择丢弃的牌。"),
                (Id: "70139", Strength: 7, Group: Group.Silver, Faction: Faction.ScoiaTael, Effect: typeof(TreantBoar), Info: "造成3点伤害，使目标相邻单位移至随机排，若摧毁目标，重复此能力。"),
                (Id: "70002", Strength: 5, Group: Group.Gold, Faction: Faction.Neutral, Effect: typeof(DetlaffHigherVampire), Info: "选择牌组中1张铜色单位牌，如果其战力高于自身，吞噬该单位，并获得等同于其战力的增益。否则，打出该单位，并在回合结束时将其摧毁。"),
                (Id: "43006", Strength: 10, Group: Group.Silver, Faction: Faction.NorthernRealms, Effect: typeof(Nenneke), Info: "将墓场3张铜色/银色单位牌放回牌组。该效果视为复活。"),
                (Id: "70153", Strength: 7, Group: Group.Copper, Faction: Faction.Nilfgaard, Effect: typeof(VanMoorleheHunter), Info: "使牌组中1个战力大于1的铜色单位受到其战力一半的伤害，并造成等同于其所失去战力的伤害。"),
                (Id: "70151", Strength: 9, Group: Group.Silver, Faction: Faction.Nilfgaard, Effect: typeof(PhilippevanMoorlehem), Info: "使牌组中1个战力大于1的单位受到其战力一半的伤害，并造成等同于其所失去战力的伤害。"),
                (Id: "70150", Strength: 6, Group: Group.Gold, Faction: Faction.Nilfgaard, Effect: typeof(VincentvanMoorlehem), Info: "检视对方牌组3张战力大于1的非间谍铜色/银色单位牌，选择1张使其战力降至1点，并造成等同于其所失去战力的伤害。"),
                (Id: "70152", Strength: 9, Group: Group.Copper, Faction: Faction.Nilfgaard, Effect: typeof(VanMoorlehemsCupbearer), Info: "每2回合开始时，随机隐匿1张铜色手牌，随后将其治愈。"),
                (Id: "70201", Strength: 7, Group: Group.Gold, Faction: Faction.Nilfgaard, Effect: typeof(Rience), Info: "摧毁1个敌军单位，使其相邻单位各获得等同于其战力一半的增益。"),
                (Id: "70202", Strength: 7, Group: Group.Silver, Faction: Faction.Nilfgaard, Effect: typeof(RamonTyrconnel), Info: "对1个敌军单位造成4点伤害，回合结束时，若位于手牌则揭示自身，并重复此能力。"),
            };
            var data = new GwentCardDataService();
            foreach (var rule in expected)
            {
                var card = GwentMap.CardMap[rule.Id];
                Assert.Equal(rule.Strength, card.Strength);
                Assert.Equal(rule.Group, card.Group);
                Assert.Equal(rule.Faction, card.Faction);
                Assert.Equal(rule.Id == "43021" ? CardType.Special : CardType.Unit, card.CardType);
                Assert.Equal(rule.Info, card.Info);
                Assert.Equal(rule.Effect, data.GetType(rule.Id));
                Assert.True(DiyAiCardPool.IsUserDeckCard(rule.Id));
                Assert.False(card.IsDerive);
            }
            Assert.True(GwentMap.CardMap[CardId.IrisShade].IsCountdown);
            Assert.Equal(2, GwentMap.CardMap[CardId.IrisShade].Countdown);
            Assert.False(GwentMap.CardMap[CardId.Ulle].IsCountdown);
            Assert.Equal(0, GwentMap.CardMap[CardId.Ulle].Countdown);
            Assert.Equal(new[] { Categorie.Mage }, GwentMap.CardMap[CardId.Rience].Categories);
            Assert.Equal(new[] { Categorie.Officer }, GwentMap.CardMap[CardId.RamonTyrconnel].Categories);
            Assert.Equal("c10001100", GwentMap.CardMap[CardId.Rience].CardArtsId);
            Assert.Equal("202446", GwentMap.CardMap[CardId.RamonTyrconnel].CardArtsId);
            var roots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            foreach (var language in new[] { "cn", "en", "pl", "ru" })
            {
                var locales = roots.Select(root => JsonConvert.DeserializeObject<GameLocale>(
                    File.ReadAllText(FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                foreach (var rule in expected)
                {
                    Assert.All(locales.Skip(1), locale =>
                    {
                        Assert.Equal(locales[0].CardLocales[rule.Id].Name, locale.CardLocales[rule.Id].Name);
                        Assert.Equal(locales[0].CardLocales[rule.Id].Info, locale.CardLocales[rule.Id].Info);
                    });
                    if (language == "cn")
                        Assert.All(locales, locale => Assert.Equal(rule.Info, locale.CardLocales[rule.Id].Info));
                }
            }
            var assets = "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets";
            var groupText = File.ReadAllText(FindRepositoryFile($"{assets}/AddressableAssetsData/AssetGroups/Default Local Group.asset"));
            foreach (var art in new[] { "c10001100", "d19330000" })
            {
                var imagePath = FindRepositoryFile($"{assets}/Addressables/Cards/{art}.png");
                Assert.True(new FileInfo(imagePath).Length > 100000);
                var meta = File.ReadAllText(imagePath + ".meta");
                var guid = Regex.Match(meta, @"(?m)^guid: ([0-9a-f]+)").Groups[1].Value;
                Assert.Equal(32, guid.Length);
                Assert.Contains($"m_GUID: {guid}", groupText);
                Assert.Contains($"m_Address: {art}\n", groupText.Replace("\r\n", "\n"));
            }
        }

        [Fact]
        public void SeptemberThirteenthFirstBatchMatchesRulesMetadataAndLocales()
        {
            var expected = new Dictionary<string, string>
            {
                ["64004"] = "将1个铜色单位从己方墓场放回牌组。该效果视为复活。",
                [CardId.Ulle] = "每回合开始时，复活此单位。每回合结束时，与敌方最弱单位对决，若存活，对自身造成1点削弱，并改变自身的锁定状态。"
            };
            var data = new GwentCardDataService();
            Assert.Equal(typeof(DimunSmuggler), data.GetType("64004"));
            Assert.Equal(typeof(Ulle), data.GetType(CardId.Ulle));
            Assert.Equal(10, GwentMap.CardMap["64004"].Strength);
            Assert.Equal(Group.Copper, GwentMap.CardMap["64004"].Group);
            Assert.Equal(3, GwentMap.CardMap[CardId.Ulle].Strength);
            Assert.Equal(Group.Silver, GwentMap.CardMap[CardId.Ulle].Group);
            Assert.Equal(0, GwentMap.CardMap[CardId.Ulle].Countdown);
            Assert.False(GwentMap.CardMap[CardId.Ulle].IsCountdown);
            Assert.Equal(new[] { Categorie.Cursed, Categorie.ClanAnCraite }, GwentMap.CardMap[CardId.Ulle].Categories);
            foreach (var rule in expected)
            {
                Assert.Equal(rule.Value, GwentMap.CardMap[rule.Key].Info);
                Assert.Equal(Faction.Skellige, GwentMap.CardMap[rule.Key].Faction);
                Assert.Equal(CardType.Unit, GwentMap.CardMap[rule.Key].CardType);
                Assert.True(DiyAiCardPool.IsUserDeckCard(rule.Key));
                Assert.False(GwentMap.CardMap[rule.Key].IsDerive);
            }
            var roots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            foreach (var language in new[] { "cn", "en", "pl", "ru" })
            {
                var locales = roots.Select(root => JsonConvert.DeserializeObject<GameLocale>(
                    File.ReadAllText(FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                foreach (var rule in expected)
                {
                    Assert.All(locales.Skip(1), locale =>
                    {
                        Assert.Equal(locales[0].CardLocales[rule.Key].Name, locale.CardLocales[rule.Key].Name);
                        Assert.Equal(locales[0].CardLocales[rule.Key].Info, locale.CardLocales[rule.Key].Info);
                    });
                    if (language == "cn")
                        Assert.All(locales, locale => Assert.Equal(rule.Value, locale.CardLocales[rule.Key].Info));
                }
            }
        }

        [Fact]
        public void FilavandrelLinkedCardsMatchActiveScoiaTaelSilverSpecialPool()
        {
            var eligible = GwentMap.GetGenerateCardsId(card =>
                card.Faction == Faction.ScoiaTael && card.Is(Group.Silver, CardType.Special));
            Assert.NotEmpty(eligible);
            Assert.Equal(eligible.OrderBy(id => id),
                GwentMap.CardMap[CardId.Filavandrel].LinkedCards.OrderBy(id => id));
        }

        [Fact]
        public void SeptemberEleventhFirstBatchMatchesRulesMetadataAndLocales()
        {
            var expected = new[]
            {
                (Id: "70139", Strength: 7, Group: Group.Silver, Faction: Faction.ScoiaTael,
                    Effect: typeof(TreantBoar), Info: "造成3点伤害，使目标相邻单位移至随机排，若摧毁目标，重复此能力。"),
                (Id: "43021", Strength: 0, Group: Group.Silver, Faction: Faction.NorthernRealms,
                    Effect: typeof(VandergriftSBlade), Info: "造成10点伤害，若目标为铜色/银色“诅咒生物”单位，则将其摧毁，并放逐所摧毁的单位。"),
                (Id: "70038", Strength: 1, Group: Group.Gold, Faction: Faction.Skellige,
                    Effect: typeof(Sigvald), Info: "每回合结束时，复活此单位。每复活2次，获得1点强化。"),
                (Id: "70109", Strength: 8, Group: Group.Copper, Faction: Faction.ScoiaTael,
                    Effect: typeof(DwarvenChariot), Info: "将2个友军单位移至同排，自身移动后使所在排1个最弱单位获得2点增益。"),
                (Id: "51003", Strength: 3, Group: Group.Leader, Faction: Faction.ScoiaTael,
                    Effect: typeof(Filavandrel), Info: "生成1张起始牌组之外的银色松鼠党“特殊”牌。"),
                (Id: "70191", Strength: 2, Group: Group.Leader, Faction: Faction.ScoiaTael,
                    Effect: typeof(DanaMeadbh), Info: "从牌组打出1张中立牌。"),
                (Id: "12011", Strength: 9, Group: Group.Gold, Faction: Faction.Neutral,
                    Effect: typeof(DandelionVainglory), Info: "从手牌中打出1张“利维亚的杰洛特”或“特莉丝·梅莉葛德”，随后抽1张牌。")
            };
            var data = new GwentCardDataService();
            foreach (var rule in expected)
            {
                var card = GwentMap.CardMap[rule.Id];
                Assert.Equal(rule.Strength, card.Strength);
                Assert.Equal(rule.Group, card.Group);
                Assert.Equal(rule.Faction, card.Faction);
                Assert.Equal(rule.Id == "43021" ? CardType.Special : CardType.Unit, card.CardType);
                Assert.Equal(rule.Info, card.Info);
                Assert.Equal(rule.Effect, data.GetType(rule.Id));
                Assert.False(card.IsDerive);
                Assert.True(DiyAiCardPool.IsUserDeckCard(rule.Id));
            }
            Assert.Equal(new[] { Categorie.Soldier, Categorie.Dwarf }, GwentMap.CardMap["70109"].Categories);
            Assert.Equal(new[] { Categorie.Leader, Categorie.Relict }, GwentMap.CardMap["70191"].Categories);
            Assert.Equal(new[] { CardId.GeraltOfRivia, CardId.TrissMerigold },
                GwentMap.CardMap[CardId.DandelionVainglory].LinkedCards);
            Assert.Equal(2, GwentMap.CardMap["70038"].Countdown);
            Assert.True(GwentMap.CardMap["70038"].IsCountdown);

            var roots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            foreach (var localeFile in Directory.EnumerateFiles(
                Path.GetDirectoryName(FindRepositoryFile($"{roots[0]}/cn.json")), "*.json"))
            {
                var fileName = Path.GetFileName(localeFile);
                if (fileName == "config.json") continue;
                var locales = roots.Select(root => JsonConvert.DeserializeObject<GameLocale>(
                    File.ReadAllText(FindRepositoryFile($"{root}/{fileName}")))).ToArray();
                foreach (var rule in expected)
                {
                    Assert.All(locales.Skip(1), locale =>
                    {
                        Assert.Equal(locales[0].CardLocales[rule.Id].Name, locale.CardLocales[rule.Id].Name);
                        Assert.Equal(locales[0].CardLocales[rule.Id].Info, locale.CardLocales[rule.Id].Info);
                    });
                    if (fileName == "cn.json")
                    {
                        Assert.All(locales, locale => Assert.Equal(rule.Info, locale.CardLocales[rule.Id].Info));
                    }
                }
            }
        }

        [Fact]
        public void SeptemberSeventhFirstBatchMatchesRulesMetadataAndChineseLocales()
        {
            var expected = new Dictionary<string, string>
            {
                [CardId.Draug] = "选择墓场中至多8个单位，将其复活为战力为1的“战鬼”至同排。",
                [CardId.NorthernRealmsDraug] = "选择墓场中至多8个单位，将其复活为战力为1的“战鬼”至同排。",
                ["70050"] = "使1个受伤或受护甲保护的友军单位与1个敌军单位对决。",
                [CardId.FeastOfBlood] = "选择一个友方吸血鬼，使其汲食一个敌方单位4点战力，若目标存活，则在右侧生成一个“吸血鸟怪”。"
            };
            var data = new GwentCardDataService();
            Assert.Equal(typeof(Draug), data.GetType(CardId.Draug));
            Assert.Equal(typeof(NorthernRealmsDraug), data.GetType(CardId.NorthernRealmsDraug));
            Assert.Equal(typeof(QueenCalanthe), data.GetType(CardId.QueenCalanthe));
            Assert.Equal(typeof(MadCharge), data.GetType("70050"));
            Assert.Equal(typeof(FeastOfBlood), data.GetType(CardId.FeastOfBlood));
            Assert.Contains("非间谍单位牌", GwentMap.CardMap[CardId.QueenCalanthe].Info);
            Assert.DoesNotContain(CardId.Draug, DiyAiCardPool.RetiredCardIds);
            Assert.False(GwentMap.CardMap[CardId.Draug].IsDerive);
            foreach (var id in expected.Keys.Append(CardId.QueenCalanthe))
            {
                Assert.True(DiyAiCardPool.IsUserDeckCard(id));
                Assert.False(GwentMap.CardMap[id].IsDerive);
            }
            Assert.Equal(10, GwentMap.CardMap[CardId.Draug].Strength);
            Assert.Equal(10, GwentMap.CardMap[CardId.NorthernRealmsDraug].Strength);
            Assert.Equal(7, GwentMap.CardMap[CardId.QueenCalanthe].Strength);
            Assert.Equal(Group.Leader, GwentMap.CardMap[CardId.QueenCalanthe].Group);
            Assert.Equal(Group.Copper, GwentMap.CardMap["70050"].Group);
            Assert.Equal(Group.Copper, GwentMap.CardMap[CardId.FeastOfBlood].Group);
            var roots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(expected, rule => Assert.Equal(rule.Value, GwentMap.CardMap[rule.Key].Info));
            foreach (var root in roots)
            {
                var locale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(FindRepositoryFile($"{root}/cn.json")));
                Assert.All(expected, rule => Assert.Equal(rule.Value, locale.CardLocales[rule.Key].Info));
                Assert.Equal(GwentMap.CardMap[CardId.QueenCalanthe].Info, locale.CardLocales[CardId.QueenCalanthe].Info);
            }
        }

        [Fact]
        public void SeptemberFifthFirstBatchMatchesPublishedRulesAndChineseLocales()
        {
            var expected = new Dictionary<string, string>
            {
                ["12042"] = "择一：对所有战力为“奇数”的敌军单位造成3点伤害；对所有战力为“偶数”的敌军单位造成3点伤害；或从牌组打出1个铜色/银色单位。",
                ["22012"] = "择一：使位于手牌、牌组和己方半场除自身外的所有“残物”单位获得2点强化；或从牌组打出1张铜色/银色“残物”牌，并使其获得2点强化。",
                ["52012"] = "迫使2个同排的敌军单位相互对决。获得等同于此对决造成伤害次数的增益。",
                ["53014"] = "选定一排，对左右两侧末端的单位各造成6点伤害，己方半场每有1个未翻开的“伏击”单位，伤害提高1点。",
                ["70088"] = "将己方墓场中所有的“小雾妖”放回牌组底端。在对方单排降下“蔽日浓雾”，己方回合中，若有“倾盆大雨”灾厄效果出现在敌方半场，重复此能力。",
                ["70089"] = "对1个友军单位造成9点伤害，生成1个战力等同于其失去战力的“斯瓦勃洛狂信者”，并使其具有佚亡。",
                ["70099"] = "对手牌和牌组的所有战力不小于2的非间谍单位造成2点伤害，随后使其获得2点强化。将牌组中战力不大于2的非间谍单位移至己方墓场。",
                ["70110"] = "自身战力不低于手牌数时，召唤此单位。",
                ["70148"] = "每回合结束时，若对方同排没有高于自身战力的单位，汲食该排1个最强敌军单位1点战力。",
                ["70170"] = "对方半场每有1个“蔽日浓雾”灾厄效果，便获得1回合免疫。每回合结束时，使对方同排最强的1个敌军单位受到等同于自身基础战力一半的伤害，并将其移动至随机排。",
            };
            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(expected, rule => Assert.Equal(rule.Value, GwentMap.CardMap[rule.Key].Info));
            foreach (var root in localeRoots)
            {
                var locale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                    FindRepositoryFile($"{root}/cn.json")));
                Assert.All(expected, rule => Assert.Equal(rule.Value, locale.CardLocales[rule.Key].Info));
                Assert.Equal("从牌组打出1个铜色/银色单位。", locale.MenuLocales["Sihil_3_PlayUnit"]);
                var weavess = locale.CardLocales[CardId.WeavessIncantation].Info;
                Assert.DoesNotContain("” 牌", weavess);
                Assert.DoesNotContain("择一", locale.MenuLocales["WeavessIncantation_1_Strenghten"]);
                Assert.DoesNotContain("择一", locale.MenuLocales["WeavessIncantation_2_PlayRelict"]);
                Assert.DoesNotContain("打出", locale.MenuLocales["WeavessIncantation_1_Strenghten"]);
                Assert.Contains("打出", locale.MenuLocales["WeavessIncantation_2_PlayRelict"]);
            }
        }

        [Fact]
        public void SeptemberSecondFirstBatchMatchesPublishedRulesAndChineseLocales()
        {
            var redRider = GwentMap.CardMap[CardId.RedRider];
            Assert.True(redRider.IsCountdown);
            Assert.Equal(3, redRider.Countdown);
            Assert.DoesNotContain("随机单位", GwentMap.CardMap[CardId.Ihuarraquax].Info);
            Assert.Contains("驱动：伤害增加1点", GwentMap.CardMap[CardId.ReinforcedTrebuchet].Info);
            Assert.DoesNotContain("铜色/银色", GwentMap.CardMap[CardId.MorennForestChild].Info);
            Assert.Contains("放逐所摧毁的单位", GwentMap.CardMap[CardId.Morenn].Info);
            Assert.Contains("3个“吸血鬼”或“野兽”单位", GwentMap.CardMap[CardId.DetlaffCrimsonCurse].Info);
            Assert.Equal("吸血鸟怪", GwentMap.CardMap[CardId.Plumard].Name);
            Assert.Equal(
                "位于己方半场、手牌或牌组：友军“吸血鬼”单位摧毁单位时获得1点增益。同排非同名单位汲食时，汲食同目标1点战力。",
                GwentMap.CardMap[CardId.Plumard].Info);
            Assert.Contains("生成一个“吸血鸟怪”", GwentMap.CardMap[CardId.FeastOfBlood].Info);
            Assert.Contains("位于手牌、牌组：", GwentMap.CardMap[CardId.SirScratchALot].Info);
            Assert.DoesNotContain("己方半场：", GwentMap.CardMap[CardId.SirScratchALot].Info);
            Assert.Equal(7, GwentMap.CardMap[CardId.ArtoriusVigo].Strength);
            Assert.Equal("每2回合开始时，造成等同于受伤量的伤害。", GwentMap.CardMap["70025"].Info);

            var changedIds = new[]
            {
                CardId.Ihuarraquax,
                CardId.ReinforcedTrebuchet,
                CardId.MorennForestChild,
                CardId.Morenn,
                CardId.RedRider,
                CardId.DetlaffCrimsonCurse,
                CardId.Plumard,
                CardId.SirScratchALot,
                CardId.FeastOfBlood,
                CardId.ArtoriusVigo,
                "70025"
            };
            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            var chineseLocales = localeRoots.Select(root =>
                JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                    FindRepositoryFile($"{root}/cn.json")))).ToArray();

            Assert.All(changedIds, id => Assert.All(chineseLocales, locale =>
            {
                Assert.Equal(GwentMap.CardMap[id].Name, locale.CardLocales[id].Name);
                Assert.Equal(GwentMap.CardMap[id].Info, locale.CardLocales[id].Info);
            }));
        }

        [Fact]
        public void AugustThirtiethThirdBatchMatchesPublishedRules()
        {
            Assert.Equal(3, GwentMap.CardMap[CardId.EndregaQueen].Strength);
            Assert.Equal(7, GwentMap.CardMap[CardId.SirScratchALot].Strength);

            Assert.Contains(
                HideTag.Zoltan,
                GwentMap.CardMap[CardId.ZoltanWarrior].HideTags);
            Assert.Contains(
                HideTag.Zoltan,
                GwentMap.CardMap[CardId.ZoltansCompany].HideTags);
            Assert.DoesNotContain(
                HideTag.Zoltan,
                GwentMap.CardMap[CardId.DwarfMiner].HideTags ?? Array.Empty<HideTag>());
            Assert.Equal(
                "从手牌中打出1张“利维亚的杰洛特”或“特莉丝·梅莉葛德”，随后抽1张牌。",
                GwentMap.CardMap[CardId.DandelionVainglory].Info);
        }

        [Fact]
        public void AugustThirtiethFirstBatchMatchesMetadataLocalesEffectsAndAssets()
        {
            var egmond = GwentMap.CardMap[CardId.Egmond];
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.Egmond));
            Assert.False(egmond.IsDerive);
            Assert.Equal("埃格蒙德", egmond.Name);
            Assert.Equal(11, egmond.Strength);
            Assert.Equal(Group.Silver, egmond.Group);
            Assert.Equal(Faction.NorthernRealms, egmond.Faction);
            Assert.Equal(CardType.Unit, egmond.CardType);
            Assert.Contains(Categorie.Soldier, egmond.Categories);
            Assert.Equal("202648", egmond.CardArtsId);
            Assert.Equal(
                "移除1个友军单位的增益，对1个敌军单位造成等同于其所失去战力的伤害。每2回合结束时，重复此能力。",
                egmond.Info);

            Assert.Equal(
                "造成3点伤害。每回合结束时，使其它最弱的友军猎魔人单位获得1点增益，随后重复一次。遗愿：在对方同排生成1个“农民”单位。",
                GwentMap.CardMap[CardId.CoënofPoviss].Info);

            var dataService = new GwentCardDataService();
            Assert.Equal(typeof(Egmond), dataService.GetType(CardId.Egmond));
            Assert.Equal(typeof(RocheMerciless), dataService.GetType(CardId.RocheMerciless));

            Assert.Equal(2, GwentMap.CardMap["70038"].Countdown);
            Assert.True(GwentMap.CardMap["70038"].IsCountdown);
            Assert.Equal(2, GwentMap.CardMap[CardId.WraithSorcerer].Countdown);
            Assert.True(GwentMap.CardMap[CardId.WraithSorcerer].IsCountdown);
            Assert.Equal(3, GwentMap.CardMap[CardId.EndregaQueen].Countdown);
            Assert.True(GwentMap.CardMap[CardId.EndregaQueen].IsCountdown);

            Assert.Equal(
                "择一：打出牌组中1张战力不高于自身的银色/铜色“泰莫利亚”单位牌；摧毁1个背面向上的伏击敌军单位。",
                GwentMap.CardMap[CardId.RocheMerciless].Info);
            Assert.Equal(
                "将1个非“辅助”友军铜色单位洗回牌组，然后从牌组打出1张随机铜色单位牌。",
                GwentMap.CardMap["70017"].Info);
            Assert.Contains("造成10点伤害", GwentMap.CardMap[CardId.VandergriftSBlade].Info);
            Assert.Contains("摧毁护甲数值", GwentMap.CardMap["70033"].Info);
            Assert.Equal(
                "生成1个铜色“辛德拉”单位，随后将每种各1张“辛德拉”铜色单位牌加入牌组底端。",
                GwentMap.CardMap[CardId.QueenAdalia].Info);
            Assert.Contains("“辛特拉”单位", GwentMap.CardMap[CardId.CintrianKnight].Info);
            Assert.Contains("加入牌组底端", GwentMap.CardMap[CardId.CintrianEnvoy].Info);
            Assert.Contains(Categorie.Special, GwentMap.CardMap[CardId.CursedScroll].Categories);
            Assert.Contains(Categorie.Item, GwentMap.CardMap[CardId.CursedScroll].Categories);

            var changedIds = new[]
            {
                CardId.RocheMerciless, "43021", "70017", "70033", "70038",
                CardId.QueenAdalia, CardId.CintrianKnight, CardId.CintrianEnvoy,
                CardId.CursedScroll, CardId.WraithSorcerer, CardId.EndregaQueen,
                CardId.Egmond
            };
            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id => Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                }));
            });

            var chinese = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile("src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));
            Assert.All(changedIds, id =>
            {
                Assert.Equal(GwentMap.CardMap[id].Name, chinese.CardLocales[id].Name);
                Assert.Equal(GwentMap.CardMap[id].Info, chinese.CardLocales[id].Info);
            });

            const string assets =
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables";
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Cards/d22220000.png")));
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Miniatures/d22220000_slot.png")));
            var fullGroup = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Default Local Group.asset"));
            var miniatureGroup = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Miniatures.asset"));
            Assert.Contains("m_GUID: c06e160d05cf5374ab769dc894130831", fullGroup);
            Assert.Contains("m_Address: d22220000", fullGroup);
            Assert.Contains("m_GUID: ccb3a2b607d547fa93417cddcd2afc73", miniatureGroup);
            Assert.Contains("m_Address: d22220000_slot", miniatureGroup);
        }

        [Fact]
        public void AugustFourteenthBatchMatchesPoolMetadataLocalesAndAssets()
        {
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.FreixenetAndBraine));
            Assert.DoesNotContain(CardId.FreixenetAndBraine, DiyAiCardPool.RetiredCardIds);
            Assert.Equal("菲斯奈特", GwentMap.CardMap[CardId.FreixenetAndBraine].Name);

            Assert.Contains(CardId.WarCouncil, DiyAiCardPool.RetiredCardIds);
            Assert.False(DiyAiCardPool.IsUserDeckCard(CardId.WarCouncil));
            Assert.True(GwentMap.CardMap[CardId.WarCouncil].IsDerive);
            Assert.Equal("c10002300", GwentMap.CardMap[CardId.WraithSorcerer].CardArtsId);
            Assert.StartsWith("选定一排，对左右两侧末端的单位各造成6点伤害", GwentMap.CardMap[CardId.Milaen].Info);
            Assert.Equal(
                "对1个敌军单位造成7点伤害，若目标处于锁定状态，则伤害翻倍。或将对方1张被揭示的单位牌战力降为1点。",
                GwentMap.CardMap[CardId.Serrit].Info);

            var girl = GwentMap.CardMap[CardId.GirlWhoDrankBrokilonWater];
            Assert.True(DiyAiCardPool.IsUserDeckCard(girl.CardId));
            Assert.Equal("饮下布洛奇隆之水的少女", girl.Name);
            Assert.Equal(4, girl.Strength);
            Assert.Equal(Group.Gold, girl.Group);
            Assert.Equal(Faction.ScoiaTael, girl.Faction);
            Assert.Contains(Categorie.Dryad, girl.Categories);
            Assert.Equal("c10001700", girl.CardArtsId);
            Assert.Equal(
                "在己方其它排生成1张佚亡原始同名牌。每回合开始时，变为同排最强非同名“树精”单位的原始同名牌。",
                girl.Info);

            Assert.All(GwentMap.CardMap.Values, card =>
            {
                Assert.DoesNotContain("己方场上", card.Info ?? string.Empty);
                Assert.DoesNotContain("敌方场上", card.Info ?? string.Empty);
            });

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            var changedIds = new[]
            {
                CardId.FreixenetAndBraine, CardId.WraithSorcerer, CardId.Serrit,
                CardId.Milaen, CardId.GirlWhoDrankBrokilonWater
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id => Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                }));
            });

            var chinesePaths = localeRoots.Select(root => FindRepositoryFile($"{root}/cn.json"));
            Assert.All(chinesePaths, path =>
            {
                var text = File.ReadAllText(path);
                Assert.DoesNotContain("己方场上", text);
                Assert.DoesNotContain("敌方场上", text);
            });
            var chinese = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(chinesePaths.First()));
            Assert.All(changedIds, id =>
            {
                Assert.Equal(GwentMap.CardMap[id].Name, chinese.CardLocales[id].Name);
                Assert.Equal(GwentMap.CardMap[id].Info, chinese.CardLocales[id].Info);
            });

            var assets = "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables";
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Cards/c10001700.png")));
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Cards/c10002300.png")));
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Miniatures/c10001700_slot.png")));
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Miniatures/c10002300_slot.png")));
            var fullGroup = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Default Local Group.asset"));
            var miniatureGroup = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Miniatures.asset"));
            Assert.Contains("m_Address: c10001700", fullGroup);
            Assert.Contains("m_Address: c10002300", fullGroup);
            Assert.Contains("m_Address: c10001700_slot", miniatureGroup);
            Assert.Contains("m_Address: c10002300_slot", miniatureGroup);
        }

        [Fact]
        public void AugustEleventhFirstBatchMatchesPoolMetadataLocalesAndAssets()
        {
            var changedIds = new[]
            {
                CardId.HeftyHelge, CardId.DwarfMiner, CardId.DwarvenChariot,
                CardId.VanMoorlehemsCupbearer, CardId.MageInfiltrator,
                CardId.WraithSorcerer, CardId.Rumourmonger,
                CardId.CongregationCleric, CardId.TridamInfantry,
                CardId.Crowmother, CardId.Svalblod, CardId.ArnjolfThePatricide,
                "70038", CardId.Sigrdrifa
            };
            Assert.All(changedIds, id => Assert.True(GwentMap.CardMap.ContainsKey(id)));
            Assert.All(new[] { CardId.Rumourmonger }, id =>
            {
                Assert.True(DiyAiCardPool.IsUserDeckCard(id));
                Assert.DoesNotContain(id, DiyAiCardPool.RetiredCardIds);
            });

            Assert.Equal(1, GwentMap.CardMap[CardId.HeftyHelge].Countdown);
            Assert.True(GwentMap.CardMap[CardId.HeftyHelge].IsCountdown);
            Assert.Equal(8, GwentMap.CardMap[CardId.DwarfMiner].Strength);
            Assert.Contains("牌组", GwentMap.CardMap[CardId.DwarfMiner].Info);
            Assert.Contains("将2个友军单位", GwentMap.CardMap[CardId.DwarvenChariot].Info);
            Assert.Equal(2, GwentMap.CardMap[CardId.VanMoorlehemsCupbearer].Countdown);
            Assert.Contains("敌军非间谍铜色单位", GwentMap.CardMap[CardId.MageInfiltrator].Info);
            Assert.Contains("被揭示的非间谍敌方铜色单位牌", GwentMap.CardMap[CardId.MageInfiltrator].Info);
            Assert.Equal("4点护甲。", GwentMap.CardMap[CardId.TridamInfantry].Info);
            Assert.DoesNotContain("战力不小于2", GwentMap.CardMap[CardId.CongregationCleric].Info);
            Assert.False(GwentMap.CardMap[CardId.Crowmother].IsDoomed);
            Assert.DoesNotContain("佚亡", GwentMap.CardMap[CardId.Crowmother].Info);
            Assert.Contains("非间谍单位", GwentMap.CardMap[CardId.Svalblod].Info);
            Assert.Equal(
                "摧毁双方所有战力不高于3的单位。",
                GwentMap.CardMap[CardId.ArnjolfThePatricide].Info);
            Assert.DoesNotContain(CardId.ArnjolfThePatricide, DiyAiCardPool.RetiredCardIds);
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.ArnjolfThePatricide));
            Assert.False(GwentMap.CardMap[CardId.ArnjolfThePatricide].IsDerive);
            Assert.Equal(
                "每回合结束时，复活此单位。每复活2次，获得1点强化。",
                GwentMap.CardMap["70038"].Info);
            Assert.Equal(
                "复活1个史凯利杰铜色/银色单位。",
                GwentMap.CardMap[CardId.Sigrdrifa].Info);

            var rumourmonger = GwentMap.CardMap[CardId.Rumourmonger];
            Assert.Equal(7, rumourmonger.Strength);
            Assert.Equal(Group.Copper, rumourmonger.Group);
            Assert.Equal(Faction.Nilfgaard, rumourmonger.Faction);
            Assert.Contains(Categorie.Soldier, rumourmonger.Categories);
            Assert.Equal("202319", rumourmonger.CardArtsId);

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id => Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                }));
            });

            var chinese = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile("src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));
            Assert.All(changedIds, id =>
            {
                Assert.Equal(GwentMap.CardMap[id].Name, chinese.CardLocales[id].Name);
                Assert.Equal(GwentMap.CardMap[id].Info, chinese.CardLocales[id].Info);
            });

            var assets = "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables";
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Cards/d18990000.png")));
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Miniatures/d18990000_slot.png")));
        }

        [Fact]
        public void AugustEleventhSecondBatchMatchesMetadataLocalesAndAssets()
        {
            var changedIds = new[]
            {
                CardId.WarCouncil, CardId.GeraltAard, CardId.Ves, CardId.Gremist,
                "70002", CardId.BowDryad, CardId.Ulle,
                CardId.DrummondPillager, CardId.HawkerSmuggler, CardId.SavageBear,
                CardId.AlbaArmoredCavalry, CardId.SiegeSupport, CardId.DamnedSorceress
            };
            Assert.All(changedIds, id => Assert.True(GwentMap.CardMap.ContainsKey(id)));

            var warCouncil = GwentMap.CardMap[CardId.WarCouncil];
            Assert.False(DiyAiCardPool.IsUserDeckCard(CardId.WarCouncil));
            Assert.Equal(Group.Gold, warCouncil.Group);
            Assert.Equal(Faction.Nilfgaard, warCouncil.Faction);
            Assert.Equal(CardType.Special, warCouncil.CardType);
            Assert.Equal(CardUseInfo.AnyPlace, warCouncil.CardUseInfo);
            Assert.Contains(Categorie.Tactic, warCouncil.Categories);
            Assert.Contains(Categorie.Special, warCouncil.Categories);
            Assert.Equal("d19950000", warCouncil.CardArtsId);
            Assert.True(warCouncil.IsDerive);
            Assert.Equal(
                "选择1张牌进行交换，并生成1张“尼弗迦德大门”。休战：为己方手牌添加1张“战前准备”，并使对方抽1张铜色牌并揭示它。",
                warCouncil.Info);
            Assert.Contains(CardId.NilfgaardianGate, warCouncil.LinkedCards);
            Assert.Contains(CardId.BattlePreparation, warCouncil.LinkedCards);

            var livingArmor = GwentMap.CardMap[CardId.LivingArmor];
            Assert.Equal(Group.Gold, livingArmor.Group);

            var cerysFearless = GwentMap.CardMap[CardId.CerysFearless];
            Assert.Equal(6, cerysFearless.Strength);
            Assert.Equal(0, cerysFearless.Countdown);
            Assert.Equal(
                "与1个敌军单位对决，若存活，使1名友方最强“德拉蒙女王卫队”与1个敌军单位对决。",
                cerysFearless.Info);
            Assert.Equal(7, GwentMap.CardMap[CardId.VernossielsCommando].Strength);

            Assert.Equal(7, GwentMap.CardMap[CardId.BowDryad].Strength);
            Assert.Contains("造成3点伤害", GwentMap.CardMap[CardId.BowDryad].Info);
            Assert.Contains("6点伤害", GwentMap.CardMap[CardId.DamnedSorceress].Info);
            Assert.Equal(
                "每回合开始时，复活此单位。每回合结束时，与敌方最弱单位对决，若存活，对自身造成1点削弱，并改变自身的锁定状态。",
                GwentMap.CardMap[CardId.Ulle].Info);
            Assert.DoesNotContain("部署：", GwentMap.CardMap[CardId.GeraltAard].Info);
            Assert.DoesNotContain("部署：", GwentMap.CardMap[CardId.Ves].Info);
            Assert.DoesNotContain("部署：", GwentMap.CardMap[CardId.Gremist].Info);
            Assert.DoesNotContain("择一：", GwentMap.CardMap["70002"].Info);
            Assert.All(
                new[] { CardId.DrummondPillager, CardId.HawkerSmuggler, CardId.SavageBear, CardId.AlbaArmoredCavalry, CardId.SiegeSupport },
                id => Assert.Contains("出现", GwentMap.CardMap[id].Info));

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id => Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                }));
            });

            var chinese = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile("src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));
            Assert.All(changedIds, id =>
            {
                Assert.Equal(GwentMap.CardMap[id].Name, chinese.CardLocales[id].Name);
                Assert.Equal(GwentMap.CardMap[id].Info, chinese.CardLocales[id].Info);
            });

            const string artGuid = "98e8f986c6c5f5844b8b1d8dc145e7db";
            const string slotGuid = "c2ae2ed8635e4fda8e3046cbcb01fe59";
            var assets = "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables";
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Cards/d19950000.png")));
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Miniatures/d19950000_slot.png")));
            var fullGroup = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Default Local Group.asset"));
            var slotGroup = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Miniatures.asset"));
            Assert.Contains($"m_GUID: {artGuid}", fullGroup);
            Assert.Contains("m_Address: d19950000", fullGroup);
            Assert.Contains($"m_GUID: {slotGuid}", slotGroup);
            Assert.Contains("m_Address: d19950000_slot", slotGroup);
        }

        [Fact]
        public void AugustNinthFirstBatchMatchesPoolMetadataLocalesAndAssets()
        {
            var restoredDeckCards = new[]
            {
                "70003", "70013", "70016", "70038", "70039", "70046",
                "70079", "70080", "70081", "70089", "70092", "70093",
                "70096", "70099", "70112", "70116", "70121", "70134",
                "70159", "70160", "70166", "70178", CardId.WraithSorcerer
            };
            Assert.All(restoredDeckCards, id => Assert.True(DiyAiCardPool.IsUserDeckCard(id)));
            Assert.All(new[] { "70040", "70136" }, id =>
            {
                Assert.True(GwentMap.CardMap[id].IsDerive);
                Assert.False(DiyAiCardPool.IsUserDeckCard(id));
            });

            var sorcerer = GwentMap.CardMap[CardId.WraithSorcerer];
            Assert.Equal("亡魂术士", sorcerer.Name);
            Assert.Equal(11, sorcerer.Strength);
            Assert.Equal(Faction.NorthernRealms, sorcerer.Faction);
            Assert.Equal(Group.Copper, sorcerer.Group);
            Assert.Equal(CardType.Unit, sorcerer.CardType);
            Assert.Equal(CardUseInfo.MyRow, sorcerer.CardUseInfo);
            Assert.Contains(Categorie.Mage, sorcerer.Categories);
            Assert.Contains(Categorie.Cursed, sorcerer.Categories);
            Assert.Equal("c10002300", sorcerer.CardArtsId);
            Assert.False(sorcerer.IsDerive);

            Assert.Contains(Categorie.Item, GwentMap.CardMap["70041"].Categories);
            Assert.Contains(Categorie.Item, GwentMap.CardMap["70042"].Categories);
            Assert.Equal(3, GwentMap.CardMap["70125"].Strength);
            Assert.Equal(Group.Silver, GwentMap.CardMap["70116"].Group);
            Assert.Equal(6, GwentMap.CardMap["64020"].Strength);
            Assert.Equal(5, GwentMap.CardMap["70079"].Strength);
            Assert.Contains(Categorie.Officer, GwentMap.CardMap["70079"].Categories);

            Assert.All(GwentMap.CardMap.Values,
                card => Assert.DoesNotContain("改为", card.Info ?? string.Empty));

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(locales, locale =>
                    Assert.True(locale.CardLocales.ContainsKey(CardId.WraithSorcerer)));
                Assert.All(locales.Skip(1), locale => Assert.Equal(
                    locales[0].CardLocales[CardId.WraithSorcerer].Info,
                    locale.CardLocales[CardId.WraithSorcerer].Info));
            });

            Assert.True(File.Exists(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables/Cards/c10002300.png")));
            Assert.True(File.Exists(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables/Miniatures/c10002300_slot.png")));
            Assert.True(File.Exists(FindRepositoryFile(
                "src/Cynthia.Card/src/Cynthia.Card.Server/wwwroot/scale/c10002300.png")));
            var group = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Default Local Group.asset"));
            Assert.Contains("m_Address: c10002300", group);
            var miniatures = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Miniatures.asset"));
            Assert.Contains("m_Address: c10002300_slot", miniatures);
        }

        [Fact]
        public void OriginalStarterDeckIsPlayableAndRetiredCardsAreRejected()
        {
            var starter = GwentDeck.CreateBasicDeck(0);
            Assert.True(starter.IsBasicDeck());
            Assert.All(starter.Deck, cardId => Assert.True(DiyAiCardPool.IsUserDeckCard(cardId)));

            starter.Deck[0] = "70040";
            Assert.False(starter.IsBasicDeck());
            Assert.False(starter.IsSpecialDeck());
        }

        [Fact]
        public void LeaderOnlyDeckIsAValidDraftButNotAPlayableDeck()
        {
            var draft = new DeckModel
            {
                Leader = CardId.QueenCalanthe,
                Deck = new List<string>(),
                Name = "未完成卡组",
                Id = Guid.NewGuid().ToString()
            };

            Assert.True(draft.IsHalfBasicDeck());
            Assert.True(draft.IsHalfSpecialDeck());
            Assert.False(draft.IsBasicDeck());
            Assert.False(draft.IsSpecialDeck());
        }

        [Fact]
        public void AugustThirdCardBatchIsAvailableAndMatchesPublishedValues()
        {
            var deckableDiyCards = new[]
            {
                "70002", "70005", "70011", "70026", "70027", "70059",
                "70062", "70070", "70091", "70110", "70119", "70131",
                "70133", "70155", "70157", "70161", "70172", "70190"
            };
            Assert.All(deckableDiyCards, id => Assert.True(DiyAiCardPool.IsUserDeckCard(id)));

            var generatedCards = new[] { "70006", "70071", "70162" };
            Assert.All(generatedCards, id =>
            {
                Assert.DoesNotContain(id, DiyAiCardPool.RetiredCardIds);
                Assert.True(GwentMap.CardMap[id].IsDerive);
                Assert.False(DiyAiCardPool.IsUserDeckCard(id));
            });

            Assert.Equal(2, GwentMap.CardMap["21003"].Strength);
            Assert.Equal(22, GwentMap.CardMap["70006"].Strength);
            Assert.Equal(5, GwentMap.CardMap["70002"].Strength);
            Assert.Equal(5, GwentMap.CardMap["22001"].Strength);
            Assert.Equal(4, GwentMap.CardMap["70110"].Strength);
            Assert.Equal(8, GwentMap.CardMap["70161"].Strength);
            Assert.Equal(9, GwentMap.CardMap["70131"].Strength);
            Assert.Equal(8, GwentMap.CardMap["70155"].Strength);
            Assert.Equal(2, GwentMap.CardMap["70172"].Strength);
            Assert.Contains(Categorie.Organic, GwentMap.CardMap["70157"].Categories);
            Assert.DoesNotContain(Categorie.Alchemy, GwentMap.CardMap["70157"].Categories);
            Assert.Equal("克鲁姆国王", GwentMap.CardMap["70190"].Name);

            Assert.Equal("生成1张银色“有机”牌。", GwentMap.CardMap["21003"].Info);
            Assert.Contains("手牌中的1个单位", GwentMap.CardMap["12027"].Info);
            Assert.Contains("伤害减半", GwentMap.CardMap["70062"].Info);
            Assert.DoesNotContain("向上取整", GwentMap.CardMap["70062"].Info);
            Assert.Contains("重复3次", GwentMap.CardMap["70119"].Info);
            Assert.Contains("额外获得3点增益", GwentMap.CardMap["70133"].Info);
            Assert.Contains("每回合开始时", GwentMap.CardMap["70172"].Info);

            var aguaraSource = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects/Neutral/Gold/Aguara.cs"));
            Assert.Contains("Aguara_1_BoostLowest", aguaraSource);
            Assert.Contains("Aguara_3_BoostHand", aguaraSource);
            Assert.Contains("GetSelectMenuCards(Card.PlayerIndex, cards", aguaraSource);
        }

        [Fact]
        public void DatabaseMigrationAllowlistMatchesRuntimeUserCardPool()
        {
            var script = File.ReadAllText(FindRepositoryFile("deploy/diy-ai/reset-card-pool.js"));
            var rangeBlock = Regex.Match(
                script,
                @"var allowedUserCardRanges = \[(?<ranges>.*?)\];",
                RegexOptions.Singleline);
            Assert.True(rangeBlock.Success);

            var migrationIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match range in Regex.Matches(rangeBlock.Groups["ranges"].Value, @"\[(\d+),\s*(\d+)\]"))
            {
                var first = int.Parse(range.Groups[1].Value);
                var last = int.Parse(range.Groups[2].Value);
                Assert.True(first <= last);
                foreach (var id in Enumerable.Range(first, last - first + 1))
                {
                    Assert.True(migrationIds.Add(id.ToString()));
                }
            }

            var runtimeIds = GwentMap.CardMap.Keys
                .Where(DiyAiCardPool.IsUserDeckCard)
                .OrderBy(id => id, StringComparer.Ordinal);
            Assert.Equal(runtimeIds, migrationIds.OrderBy(id => id, StringComparer.Ordinal));
            Assert.DoesNotContain("89009", migrationIds);
            Assert.DoesNotContain("89010", migrationIds);
            Assert.Contains("typeof id === \"string\"", script);
            Assert.Contains(
                "Object.prototype.hasOwnProperty.call(allowedUserCardIds, id)",
                script);
            Assert.DoesNotContain("\"22002\": \"70197\"", script);
            Assert.Contains("\"22003\": \"22001\"", script);
            Assert.DoesNotContain("Number(text)", script);
        }

        [Fact]
        public void ChineseClientDescriptionsFollowTheActiveCardRules()
        {
            var locale = JsonConvert.DeserializeObject<GameLocale>(
                File.ReadAllText(FindRepositoryFile(
                    "src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));

            GwentLocalizationService.ApplyChineseCardRules(locale);

            Assert.All(GwentMap.CardMap, card =>
            {
                Assert.True(locale.CardLocales.TryGetValue(card.Key, out var cardLocale));
                Assert.Equal(card.Value.Name, cardLocale.Name);
                Assert.Equal(card.Value.Info, cardLocale.Info);
            });
            Assert.Equal("对1个敌军造成4点伤害。若目标处于锁定状态，则伤害变为7点。", locale.CardLocales["44016"].Info);
            Assert.Contains("最强单位", locale.CardLocales["14019"].Info);
            Assert.Contains("最弱单位", locale.CardLocales["14019"].Info);
        }

        [Fact]
        public void LocalizationUpdatePolicyCoversFreshAndStaleClients()
        {
            var current = new Version(1, 0, 0, 168);
            var stale = new Version(1, 0, 0, 167);

            Assert.True(LocalizationUpdatePolicy.ShouldDownloadLocales(false, current, current));
            Assert.True(LocalizationUpdatePolicy.ShouldDownloadLocales(false, stale, current));
            Assert.True(LocalizationUpdatePolicy.ShouldDownloadLocales(true, stale, current));
            Assert.True(LocalizationUpdatePolicy.ShouldDownloadLocales(true, null, current));
            Assert.False(LocalizationUpdatePolicy.ShouldDownloadLocales(true, current, current));
        }

        [Fact]
        public void UnityClientUsesPortableLocaleSynchronization()
        {
            var serviceSource = Regex.Replace(
                File.ReadAllText(FindRepositoryFile(
                    "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Code/GwentClientService.cs")),
                @"\s+",
                " ");
            var handlerSource = Regex.Replace(
                File.ReadAllText(FindRepositoryFile(
                    "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Script/ResourceManagement/TextLocalizationFileHandler.cs")),
                @"\s+",
                " ");

            Assert.Contains(
                "LocalizationUpdatePolicy.ShouldDownloadLocales( fileHandler.AreFilesDownloaded(), localesWereLastUpdatedTo, serverVersion)",
                serviceSource);
            Assert.Contains(
                "PlayerPrefs.GetString(\"LocalizationVersion\", \"0.0.0.0\")",
                serviceSource);
            Assert.DoesNotContain(
                "!fileHandler.AreFilesDownloaded() && clientVersion != serverVersion",
                serviceSource);
            Assert.Contains(
                "#else _directoryPath = Application.persistentDataPath; #endif",
                handlerSource);
        }

        [Fact]
        public void AiZeroThroughFiveKeepAllRuntimeCardDependencies()
        {
            var players = new AIPlayer[]
            {
                new GeraltNovaAI(),
                new SoldierTrainAI(),
                new MillAI(),
                new AuberonKingAI(),
                new IronFalconAI(),
                new ReaverHunterAI()
            };

            Assert.All(players, player =>
            {
                Assert.True(GwentMap.CardMap.ContainsKey(player.Deck.Leader));
                Assert.All(player.Deck.Deck, cardId =>
                {
                    Assert.True(GwentMap.CardMap.ContainsKey(cardId));
                    Assert.DoesNotContain(cardId, DiyAiCardPool.RetiredCardIds);
                });
            });
        }

        [Fact]
        public void DiyWeatherRulesRemainExplicitExceptions()
        {
            Assert.Equal(10, GwentMap.CardMap["12009"].Strength);
            Assert.Contains("最强单位", GwentMap.CardMap["14019"].Info);
            Assert.Contains("最弱单位", GwentMap.CardMap["14019"].Info);
            Assert.True(typeof(IHandlesEvent<AfterCardMove>).IsAssignableFrom(typeof(AleOfTheAncestors)));
            Assert.True(typeof(IHandlesEvent<AfterCardMove>).IsAssignableFrom(typeof(BloodMoonStatus)));
            Assert.True(typeof(IHandlesEvent<AfterCardMove>).IsAssignableFrom(typeof(PitTrapStatus)));
        }

        [Fact]
        public void QuenAvailabilityAndDescriptionMatchTheImmediateShieldRule()
        {
            const string expectedInfo =
                "选择手牌中的1个铜色/银色单位，使其及手牌、牌组中的同名牌获得2点增益和护盾。护盾可阻挡1次伤害；已有护盾的单位不能被选中。";
            Assert.Equal(expectedInfo, GwentMap.CardMap[CardId.Quen].Info);
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.Quen));
            Assert.False(GwentMap.CardMap[CardId.Quen].IsDerive);

            var expectedInfoByLanguage = new Dictionary<string, string>
            {
                ["cn"] = expectedInfo,
                ["en"] = "Choose a Bronze or Silver unit in your hand. Boost it and all copies of it in your hand and deck by 2, then give them Shield. Shield blocks one instance of damage; units that already have Shield cannot be chosen.",
                ["pl"] = "Wybierz brązową lub srebrną jednostkę w swojej ręce. Wzmocnij ją oraz wszystkie jej kopie w ręce i talii o 2 i daj im Tarczę. Tarcza blokuje jedno źródło obrażeń; nie można wybrać jednostki, która już ma Tarczę.",
                ["ru"] = "Выберите бронзовый или серебряный отряд в руке. Усильте его и все его копии в руке и колоде на 2 и дайте им щит. Щит блокирует один случай урона; нельзя выбрать отряд, у которого уже есть щит."
            };
            var quenLocaleRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(quenLocaleRoots, localeRoot =>
            {
                Assert.All(expectedInfoByLanguage, language =>
                {
                    var locale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{localeRoot}/{language.Key}.json")));
                    Assert.Equal(language.Value, locale.CardLocales[CardId.Quen].Info);
                });
            });

        }

        [Fact]
        public void SaesenthessisBlazeDescriptionMatchesItsResurrectionRefillRule()
        {
            const string expectedChineseInfo =
                "放逐所有手牌，抽同等数量的牌。如果抽牌过程中牌组为空，则将墓场中的所有非领袖和非间谍单位放回牌组后继续抽牌，该效果视为复活。";
            Assert.Equal(
                expectedChineseInfo,
                GwentMap.CardMap[CardId.SaesenthessisBlaze].Info);

            var expectedInfoByLanguage = new Dictionary<string, string>
            {
                ["cn"] = expectedChineseInfo,
                ["en"] = "Deploy: Banish your hand, then draw that many cards. If your deck becomes empty while drawing, shuffle all non-Leader, non-Spying units from your graveyard into your deck and continue drawing. This counts as Resurrecting them.",
                ["pl"] = "Rozmieszczenie: Wygnaj wszystkie karty ze swojej ręki i dobierz tyle samo kart. Jeśli podczas dobierania twoja talia będzie pusta, wtasuj do niej wszystkie jednostki niebędące Dowódcami ani Szpiegami ze swojego cmentarza i kontynuuj dobieranie. Jest to traktowane jako Wskrzeszenie.",
                ["ru"] = "Размещение: изгоните все карты из руки и возьмите столько же карт. Если во время добора колода опустеет, замешайте в неё все отряды, не являющиеся лидерами или шпионами, со своего кладбища и продолжите добор. Это считается воскрешением."
            };
            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(localeRoots, localeRoot =>
            {
                Assert.All(expectedInfoByLanguage, language =>
                {
                    var locale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{localeRoot}/{language.Key}.json")));
                    Assert.Equal(
                        language.Value,
                        locale.CardLocales[CardId.SaesenthessisBlaze].Info);
                });
            });

            var source = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects/Neutral/Gold/SaesenthessisBlaze.cs"));
            Assert.Contains("unit.Effect.Resurrect", source);
            Assert.Contains("await Game.PlayerDrawCard(PlayerIndex)", source);
        }

        [Fact]
        public void AugustSecondBalancePatchMatchesPublishedRules()
        {
            Assert.Equal(5, GwentMap.CardMap[CardId.TrissTelekinesis].Strength);
            Assert.Equal(7, GwentMap.CardMap[CardId.Spotter].Strength);
            Assert.Equal(11, GwentMap.CardMap[CardId.DimunPirate].Strength);
            Assert.Equal(1, GwentMap.CardMap[CardId.DimunCorsair].Strength);
            Assert.Contains("基础战力一半", GwentMap.CardMap[CardId.Spotter].Info);
            Assert.DoesNotContain("向下取整", GwentMap.CardMap[CardId.Spotter].Info);

            var spotterSource = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects/Nilfgaard/Copper/Spotter.cs"));

            Assert.Contains("(result.Single().Status.Strength + 1) / 2", spotterSource);
        }

        [Fact]
        public void GenerateReworkMatchesPublishedRules()
        {
            Assert.Equal(2, GwentMap.CardMap["21003"].Strength);
            Assert.Equal(5, GwentMap.CardMap["42010"].Strength);
            Assert.Equal(1, GwentMap.CardMap["52013"].Strength);
            Assert.Equal(2, GwentMap.CardMap["62012"].Strength);
            Assert.Equal(3, GwentMap.CardMap["33016"].Strength);

            var expectedChineseInfo = new Dictionary<string, string>
            {
                ["12026"] = "生成任意方起始牌组中的1张铜色特殊牌。",
                ["12030"] = "生成1张起始牌组之外的铜色/银色“法术”牌。",
                ["12039"] = "根据最强单位所在排及战力奇偶，生成1个对应奇偶战力的起始牌组之外的非领袖金色单位。己方攻城/远程/近战排对应中立/怪兽/尼弗迦德，对方近战/远程/攻城排对应北方领域/松鼠党/史凯利格。",
                ["13020"] = "生成1只“恶熊”、“翼手龙”、“须岩怪”或“水鬼”。",
                ["13023"] = "择一：生成1个起始牌组之外的铜色“食腐生物”或“吸血鬼”单位，并使其获得1点增益；或摧毁1个铜色/银色“食腐生物”或“吸血鬼”单位。",
                ["13044"] = "生成对方起始牌组中的1张非间谍铜色/银色“士兵”或“军官”牌，并使其获得1点增益。",
                ["21003"] = "生成1张银色“有机”牌。",
                ["23020"] = "若落后，生成1个起始牌组之外的怪兽偶数战力铜色单位；若领先，变为奇数战力。",
                ["31004"] = "间谍。生成对方阵营的1张非间谍领袖牌，并使其获得1点增益。",
                ["33016"] = "生成1个起始牌组之外的铜色尼弗迦德“士兵”单位。",
                ["33019"] = "若落后，生成1个起始牌组之外的尼弗迦德偶数战力铜色单位；若领先，变为奇数战力。",
                ["41002"] = "生成1个铜色北方领域“诅咒生物”单位。",
                ["42010"] = "择一：生成1张起始牌组之外的铜色“炼金”牌；或从牌组打出1张铜色/银色“道具”牌。",
                ["43019"] = "若落后，生成1个起始牌组之外的北方领域偶数战力铜色单位；若领先，变为奇数战力。",
                ["51003"] = "生成1张起始牌组之外的银色松鼠党“特殊”牌。",
                ["52013"] = "择一：从牌组打出1张铜色/银色“特殊”牌；或生成1个起始牌组之外的非间谍银色“精灵”单位。",
                ["53018"] = "若落后，生成1个起始牌组之外的松鼠党偶数战力铜色单位；若领先，变为奇数战力。",
                ["53021"] = "择一：生成1个起始牌组之外的铜色“矮人”单位；或使1个单位获得7点强化。",
                ["62012"] = "择一：从牌组打出1张铜色/银色“诅咒生物”牌；或生成对方起始牌组中1张非间谍银色单位牌。",
                ["63018"] = "若落后，生成1个起始牌组之外的史凯利格偶数战力铜色单位；若领先，变为奇数战力。",
                ["63020"] = "生成1个起始牌组之外的铜色史凯利格“士兵”单位，并使其获得2点强化。"
            };
            Assert.All(expectedChineseInfo, card =>
                Assert.Equal(card.Value, GwentMap.CardMap[card.Key].Info));

            var excluded = GwentMap.GetCards()
                .Where(card => card.Is(Group.Copper, CardType.Unit))
                .Take(2)
                .Select(card => card.CardId)
                .ToArray();
            var expectedCandidates = GwentMap.GetCards()
                .Where(card => card.Is(Group.Copper, CardType.Unit))
                .Where(card => !excluded.Contains(card.CardId))
                .Select(card => card.CardId)
                .ToArray();
            Assert.Equal(
                expectedCandidates,
                GwentMap.GetGenerateCardsId(
                    card => card.Is(Group.Copper, CardType.Unit),
                    excluded));
            Assert.True(expectedCandidates.Length > 3);

            var sourcePaths = new[]
            {
                "Monsters/Leader/WhisperingHillock.cs",
                "Neutral/Gold/AguaraTrueForm.cs",
                "Neutral/Gold/TrissTelekinesis.cs",
                "Neutral/Gold/UmaSCurese.cs",
                "Neutral/Silver/BlackBlood.cs",
                "Neutral/Silver/DorregarayOfVole.cs",
                "Neutral/Silver/Garrison.cs",
                "Nilfgaard/Leader/Usurper.cs",
                "Nilfgaard/Silver/Vreemde.cs",
                "NorthernRealms/Gold/Kiyan.cs",
                "NorthernRealms/Leader/PrincessAdda.cs",
                "ScoiaTael/Gold/IsengrimOutlaw.cs",
                "ScoiaTael/Leader/Filavandrel.cs",
                "ScoiaTael/Silver/MahakamHorn.cs",
                "Skellige/Gold/Hym.cs",
                "Skellige/Silver/OrnamentalSword.cs"
            };
            var cardEffectRoot = "src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects";
            Assert.All(sourcePaths, sourcePath =>
            {
                var source = File.ReadAllText(FindRepositoryFile($"{cardEffectRoot}/{sourcePath}"));
                Assert.DoesNotContain("GetCreateCardsId", source);
                Assert.DoesNotContain(".Take(3)", source);
            });

            var umaSource = File.ReadAllText(FindRepositoryFile(
                $"{cardEffectRoot}/Neutral/Gold/UmaSCurese.cs"));
            Assert.True(
                umaSource.IndexOf("RowPosition.EnemyRow3", StringComparison.Ordinal) <
                umaSource.IndexOf("RowPosition.EnemyRow2", StringComparison.Ordinal));
            Assert.True(
                umaSource.IndexOf("RowPosition.EnemyRow2", StringComparison.Ordinal) <
                umaSource.IndexOf("RowPosition.EnemyRow1", StringComparison.Ordinal));
            Assert.True(
                umaSource.IndexOf("RowPosition.EnemyRow1", StringComparison.Ordinal) <
                umaSource.IndexOf("RowPosition.MyRow1", StringComparison.Ordinal));
            Assert.Contains("orderedCards.First", umaSource);
            Assert.Contains("if (orderedCards.Count == 0) return 0", umaSource);

            var runestoneSource = File.ReadAllText(FindRepositoryFile(
                $"{cardEffectRoot}/FactionRunestoneEffect.cs"));
            Assert.Contains("if (myPoint == enemyPoint) return 0", runestoneSource);
            Assert.Contains("myPoint < enemyPoint ? 0 : 1", runestoneSource);

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(localeRoot =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{localeRoot}/{language}.json")))).ToArray();
                Assert.All(expectedChineseInfo.Keys, cardId =>
                {
                    Assert.All(locales.Skip(1), locale =>
                        Assert.Equal(locales[0].CardLocales[cardId].Info, locale.CardLocales[cardId].Info));
                    Assert.False(string.IsNullOrWhiteSpace(locales[0].CardLocales[cardId].Info));
                });
                if (language == "cn")
                {
                    Assert.All(expectedChineseInfo, card =>
                        Assert.Equal(card.Value, locales[0].CardLocales[card.Key].Info));
                }
            });
        }

        [Fact]
        public void IceTrollUsesSelfDamageInsteadOfAGlobalDuelShieldException()
        {
            Assert.Equal(5, GwentMap.CardMap[CardId.IceTroll].Strength);
            Assert.Equal(
                "对自身造成1点伤害，随后与1个敌军单位对决。若它位于“刺骨冰霜”之下，则己方对决伤害翻倍。",
                GwentMap.CardMap[CardId.IceTroll].Info);
        }

        [Fact]
        public void TemporaryBalanceVariantsAreRetiredWithoutReusingTheirHistoricalSlots()
        {
            var originalIds = new[]
            {
                CardId.ViperWitcher,
                CardId.AnCraiteGreatsword
            };
            var retiredVariantIds = new[]
            {
                CardId.ViperWitcherA,
                CardId.ViperWitcherB,
                CardId.ViperWitcherC,
                CardId.AnCraiteGreatswordA,
                CardId.AnCraiteGreatswordB,
                CardId.AnCraiteGreatswordC
            };

            Assert.All(originalIds, id =>
            {
                Assert.DoesNotContain(id, DiyAiCardPool.RetiredCardIds);
                Assert.True(DiyAiCardPool.IsUserDeckCard(id));
                Assert.False(GwentMap.CardMap[id].IsDerive);
            });
            Assert.All(retiredVariantIds, id =>
            {
                Assert.Contains(id, DiyAiCardPool.RetiredCardIds);
                Assert.False(DiyAiCardPool.IsUserDeckCard(id));
                Assert.True(GwentMap.CardMap[id].IsDerive);
            });

            Assert.Contains("每有1张“炼金”牌", GwentMap.CardMap[CardId.ViperWitcher].Info);
            Assert.Contains("每2回合", GwentMap.CardMap[CardId.AnCraiteGreatsword].Info);

            var dataService = new GwentCardDataService();
            Assert.Equal(typeof(ViperWitcher), dataService.GetType(CardId.ViperWitcher));
            Assert.Equal(typeof(AnCraiteGreatsword), dataService.GetType(CardId.AnCraiteGreatsword));
        }

        [Fact]
        public void AugustFourthLeaderBatchIsDeckableAndMatchesPublishedValues()
        {
            var leaderIds = new[]
            {
                CardId.Meve,
                CardId.AnnaHenrietta,
                CardId.QueenCalanthe,
                CardId.DanaMeadbh
            };
            Assert.All(leaderIds, id => Assert.True(DiyAiCardPool.IsUserDeckCard(id)));
            Assert.Equal(new[] { 7, 6, 7, 2 }, leaderIds.Select(id => GwentMap.CardMap[id].Strength));
            Assert.Equal(Faction.ScoiaTael, GwentMap.CardMap[CardId.DanaMeadbh].Faction);
            Assert.Equal("203195", GwentMap.CardMap[CardId.DanaMeadbh].CardArtsId);
            Assert.Equal("从牌组打出1张中立牌。", GwentMap.CardMap[CardId.DanaMeadbh].Info);
            Assert.Equal(
                "获得1个友军铜色/银色非间谍单位的所有增益和护甲，随后将其收回牌组。然后从牌组打出1张铜色/银色非间谍单位牌。操控。",
                GwentMap.CardMap[CardId.QueenCalanthe].Info);

            var dataService = new GwentCardDataService();
            Assert.Equal(typeof(Mave), dataService.GetType(CardId.Meve));
            Assert.Equal(typeof(AnnaHenrietta), dataService.GetType(CardId.AnnaHenrietta));
            Assert.Equal(typeof(QueenCalanthe), dataService.GetType(CardId.QueenCalanthe));
            Assert.Equal(typeof(DanaMeadbh), dataService.GetType(CardId.DanaMeadbh));

            Assert.True(File.Exists(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables/Cards/203195.png")));
            Assert.True(File.Exists(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables/Miniatures/203195_slot.png")));
            var cardAddressableGroup = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Default Local Group.asset"));
            var miniatureAddressableGroup = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Miniatures.asset"));
            Assert.Contains("m_Address: 203195", cardAddressableGroup);
            Assert.Contains("m_Address: 203195_slot", miniatureAddressableGroup);
        }

        [Fact]
        public void AugustFourthSecondBatchIsAvailableAndMatchesPublishedValues()
        {
            var deckableIds = new[]
            {
                "70007", "70008", "70025", "70032", "70072",
                "70125", "70128", "70156", "70158", "70180"
            };
            Assert.All(deckableIds, id => Assert.True(DiyAiCardPool.IsUserDeckCard(id)));

            var wingIds = new[] { "70181", "70182" };
            Assert.All(wingIds, id =>
            {
                Assert.DoesNotContain(id, DiyAiCardPool.RetiredCardIds);
                Assert.True(GwentMap.CardMap[id].IsDerive);
                Assert.False(DiyAiCardPool.IsUserDeckCard(id));
            });

            Assert.Equal(11, GwentMap.CardMap["70025"].Strength);
            Assert.Equal(2, GwentMap.CardMap["70072"].Strength);
            Assert.Equal(3, GwentMap.CardMap["70125"].Strength);
            Assert.Equal(8, GwentMap.CardMap["70158"].Strength);
            Assert.Contains("非间谍", GwentMap.CardMap["70027"].Info);
            Assert.Equal(
                "每2回合开始时，造成等同于受伤量的伤害。",
                GwentMap.CardMap["70025"].Info);
            Assert.Contains("其它最弱的友军猎魔人", GwentMap.CardMap["70158"].Info);
            Assert.Equal(
                "生成左翼和右翼。在对方同排降下“刺骨冰霜”，每2回合开始时，重复此能力。若己方没有左右翼，摧毁自身。免疫。",
                GwentMap.CardMap["70180"].Info);

            var chineseLocale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile("src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));
            Assert.All(deckableIds, id =>
                Assert.Equal(chineseLocale.CardLocales[id].Info, GwentMap.CardMap[id].Info));

            var dataService = new GwentCardDataService();
            Assert.Equal(typeof(Gascon), dataService.GetType("70032"));
            Assert.Equal(typeof(Albastra), dataService.GetType("70180"));
            Assert.Equal(typeof(AlbastraRightWing), dataService.GetType("70181"));
            Assert.Equal(typeof(AlbastraLeftWing), dataService.GetType("70182"));
            Assert.Equal(typeof(Syanna), dataService.GetType("70025"));
            Assert.Equal(typeof(CoënofPoviss), dataService.GetType("70158"));

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            var changedInfoIds = new[] { "70025", "70027", "70158", "70180" };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(localeRoot =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{localeRoot}/{language}.json")))).ToArray();
                Assert.All(changedInfoIds, cardId =>
                    Assert.All(locales.Skip(1), locale =>
                        Assert.Equal(locales[0].CardLocales[cardId].Info, locale.CardLocales[cardId].Info)));
            });
        }

        [Fact]
        public void AugustFifthMonsterBatchIsAvailableAndMatchesPublishedValues()
        {
            var restoredDeckableIds = new[]
            {
                CardId.OlgierdImmortal,
                CardId.DetlaffCrimsonCurse,
                CardId.Keltullis,
                CardId.Orianna,
                CardId.IrisShade,
                CardId.Tatterwing,
                CardId.CloudGiant,
                CardId.SirScratchALot
            };
            Assert.All(restoredDeckableIds, id => Assert.True(DiyAiCardPool.IsUserDeckCard(id)));

            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.OldSpeartipAsleep));
            Assert.False(DiyAiCardPool.IsUserDeckCard(CardId.OldSpeartip));
            Assert.True(GwentMap.CardMap[CardId.OldSpeartip].IsDerive);
            Assert.Equal("老矛头：觉醒", GwentMap.CardMap[CardId.OldSpeartip].Name);

            Assert.Equal(6, GwentMap.CardMap[CardId.GeraltAard].Strength);
            Assert.Contains("攻城排", GwentMap.CardMap[CardId.GeraltAard].Info);
            Assert.Contains("怪兽”相关类型", GwentMap.CardMap[CardId.GeraltProfessional].Info);
            Assert.DoesNotContain("放逐", GwentMap.CardMap[CardId.GeraltProfessional].Info);
            Assert.Equal(9, GwentMap.CardMap[CardId.OlgierdVonEverec].Strength);
            Assert.Equal(9, GwentMap.CardMap[CardId.IrisShade].Strength);
            Assert.Contains("各添加1张", GwentMap.CardMap[CardId.IrisShade].Info);
            Assert.Equal(7, GwentMap.CardMap[CardId.Orianna].Strength);
            Assert.Equal(8, GwentMap.CardMap[CardId.CloudGiant].Strength);
            Assert.Equal(9, GwentMap.CardMap[CardId.Keltullis].Strength);
            Assert.DoesNotContain("铜色/银色", GwentMap.CardMap[CardId.DetlaffCrimsonCurse].Info);
            Assert.Contains("所有敌军单位", GwentMap.CardMap[CardId.Tatterwing].Info);
            Assert.Contains("有“野兽”单位出现在己方半场时", GwentMap.CardMap[CardId.SirScratchALot].Info);

            var dataService = new GwentCardDataService();
            Assert.Equal(typeof(GeraltAard), dataService.GetType(CardId.GeraltAard));
            Assert.Equal(typeof(GeraltProfessional), dataService.GetType(CardId.GeraltProfessional));
            Assert.Equal(typeof(OlgierdVonEverec), dataService.GetType(CardId.OlgierdVonEverec));
            Assert.Equal(typeof(OldSpeartipAsleep), dataService.GetType(CardId.OldSpeartipAsleep));
            Assert.Equal(typeof(OldSpeartip), dataService.GetType(CardId.OldSpeartip));
            Assert.Equal(typeof(Imlerith), dataService.GetType(CardId.Imlerith));
            Assert.Equal(typeof(Keltullis), dataService.GetType(CardId.Keltullis));
            Assert.Equal(typeof(SirScratchALot), dataService.GetType(CardId.SirScratchALot));
            Assert.Equal(typeof(CloudGiant), dataService.GetType(CardId.CloudGiant));

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            var changedChineseIds = new[]
            {
                CardId.GeraltProfessional, CardId.GeraltAard, CardId.OldSpeartip,
                CardId.DetlaffCrimsonCurse, CardId.Keltullis, CardId.IrisShade,
                CardId.CloudGiant, CardId.SirScratchALot, "70180"
            };
            var chineseLocales = localeRoots.Select(localeRoot =>
                JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                    FindRepositoryFile($"{localeRoot}/cn.json")))).ToArray();
            Assert.All(changedChineseIds, cardId =>
            {
                Assert.Equal(GwentMap.CardMap[cardId].Name, chineseLocales[0].CardLocales[cardId].Name);
                Assert.Equal(GwentMap.CardMap[cardId].Info, chineseLocales[0].CardLocales[cardId].Info);
                Assert.All(chineseLocales.Skip(1), locale =>
                {
                    Assert.Equal(chineseLocales[0].CardLocales[cardId].Name, locale.CardLocales[cardId].Name);
                    Assert.Equal(chineseLocales[0].CardLocales[cardId].Info, locale.CardLocales[cardId].Info);
                });
            });
        }

        [Fact]
        public void AugustSixthMonsterBatchIsAvailableAndMatchesPublishedValues()
        {
            var deckableIds = new[]
            {
                "70009", "70010", "70022", "70023", "70058", "70083", "70085", "70088",
                "70106", "70124", "70129", "70132", "70146", "70148", "70168", "70169",
                "70176", "70183", "70185", "70192"
            };
            Assert.All(deckableIds, id => Assert.True(DiyAiCardPool.IsUserDeckCard(id)));

            var generatedIds = new[] { "70107", "70108", "70186", "70187" };
            Assert.All(generatedIds, id =>
            {
                Assert.DoesNotContain(id, DiyAiCardPool.RetiredCardIds);
                Assert.True(GwentMap.CardMap[id].IsDerive);
                Assert.False(DiyAiCardPool.IsUserDeckCard(id));
            });

            Assert.Equal("70108", GwentMap.CardMap["70108"].CardId);
            Assert.Equal(6, GwentMap.CardMap["70083"].Strength);
            Assert.Equal(Group.Silver, GwentMap.CardMap["70083"].Group);
            Assert.Equal(4, GwentMap.CardMap["70009"].Strength);
            Assert.Equal(7, GwentMap.CardMap["70010"].Strength);
            Assert.Equal(4, GwentMap.CardMap["70107"].Strength);
            Assert.Equal(5, GwentMap.CardMap["70108"].Strength);
            Assert.Equal(8, GwentMap.CardMap["70168"].Strength);
            Assert.Equal(8, GwentMap.CardMap["70169"].Strength);
            Assert.Equal(8, GwentMap.CardMap["70170"].Strength);
            Assert.Equal(7, GwentMap.CardMap["70185"].Strength);
            Assert.Equal("沼泽鬼火", GwentMap.CardMap["70088"].Name);
            Assert.Contains("3个位于“刺骨冰霜”", GwentMap.CardMap["70083"].Info);
            Assert.Contains("造成6点伤害", GwentMap.CardMap["70085"].Info);
            Assert.Contains("黄金酒沫", GwentMap.CardMap["70146"].Info);
            Assert.Contains("3回合后的回合开始时", GwentMap.CardMap["70168"].Info);
            Assert.Contains("变为获得强化", GwentMap.CardMap["70169"].Info);
            Assert.Contains("自身基础战力一半", GwentMap.CardMap["70170"].Info);
            Assert.Contains("触发1个友军铜色单位的遗愿", GwentMap.CardMap["70176"].Info);
            Assert.All(GwentMap.CardMap.Values, card => Assert.DoesNotContain("说明", card.Info));

            var ignis = GwentMap.CardMap[CardId.IgnisFatuus];
            Assert.Equal("伊格尼斯·法图斯", ignis.Name);
            Assert.Equal(6, ignis.Strength);
            Assert.Equal(Group.Gold, ignis.Group);
            Assert.Equal(Faction.Monsters, ignis.Faction);
            Assert.Contains(Categorie.Relict, ignis.Categories);
            Assert.Equal("202680", ignis.CardArtsId);
            Assert.Contains("伤害变为削弱", ignis.Info);
            Assert.Equal(typeof(IgnisFatuus), new GwentCardDataService().GetType(CardId.IgnisFatuus));

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            var changedIds = new[]
            {
                "24021", "70083", "70085", "70088", "70106", "70113", "70133", "70146",
                "70147", "70158", "70168", "70169", "70170", "70176", "70192"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id =>
                    Assert.All(locales.Skip(1), locale =>
                    {
                        Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                        Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                    }));
            });

            var chinese = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile("src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));
            Assert.All(changedIds, id =>
            {
                Assert.Equal(GwentMap.CardMap[id].Name, chinese.CardLocales[id].Name);
                Assert.Equal(GwentMap.CardMap[id].Info, chinese.CardLocales[id].Info);
            });

            Assert.True(File.Exists(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables/Cards/202680.png")));
            Assert.True(File.Exists(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables/Miniatures/202680_slot.png")));
            Assert.Contains("m_Address: 202680", File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Default Local Group.asset")));
            Assert.Contains("m_Address: 202680_slot", File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/AddressableAssetsData/AssetGroups/Miniatures.asset")));
        }

        [Fact]
        public void SelectedDiyAiPotionsAreAlchemyItems()
        {
            Assert.All(new[] { "70041", "70042" }, cardId =>
            {
                var card = GwentMap.CardMap[cardId];
                Assert.True(DiyAiCardPool.IsUserDeckCard(cardId));
                Assert.False(card.IsDerive);
                Assert.Equal(Group.Copper, card.Group);
                Assert.Equal(CardType.Special, card.CardType);
                Assert.Contains(Categorie.Special, card.Categories);
                Assert.Contains(Categorie.Alchemy, card.Categories);
                Assert.Contains(Categorie.Item, card.Categories);
                Assert.Equal(3, card.Categories.Length);
            });

            var bidensSource = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects/DIY/Neutral/Copper/BidensBipinnata.cs"));
            var albizziaSource = File.ReadAllText(FindRepositoryFile(
                "src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects/DIY/Neutral/Copper/AlbizziaJulibrissin.cs"));
            Assert.Contains("for (var i = 0; i < 4 + count; i++)", bidensSource);
            Assert.Contains("for (var i = 0; i < 4 + count; i++)", albizziaSource);
            Assert.DoesNotContain("Damage(3", bidensSource);
            Assert.DoesNotContain("Boost(3", albizziaSource);
            Assert.Contains("造成2点伤害，随后重复3次", GwentMap.CardMap["70041"].Info);
            Assert.Contains("获得2点增益，随后重复3次", GwentMap.CardMap["70042"].Info);

            var expectedInfoByLanguage = new Dictionary<string, string[]>
            {
                ["cn"] = new[]
                {
                    "对最强的敌军单位造成2点伤害，随后重复3次。己方墓场每有1张“合欢茎魔药”，则额外重复1次。",
                    "使最弱的友军单位获得2点增益，随后重复3次。己方墓场每有1张“鬼针草煎药”，则额外重复1次。"
                },
                ["en"] = new[]
                {
                    "Damage the highest enemy by 2, then repeat 3 times.\nFor each White Raffard's Decoction in your graveyard, repeat an additional time.",
                    "Boost the lowest ally by 2, then repeat 3 times.\nFor each Giga Scorpion Decoction in your graveyard, repeat an additional time."
                },
                ["pl"] = new[]
                {
                    "Zadaj najsilniejszemu wrogowi 2 pkt obrażeń, a następnie powtórz 3 razy.\nZa każdą kartę „Odwar Raffarda Białego” na swoim cmentarzu powtórz dodatkowy raz.",
                    "Wzmocnij najsłabszego sojusznika o 2 pkt, a następnie powtórz 3 razy.\nZa każdą kartę „Wyciąg z Gigaskorpiona” na swoim cmentarzu powtórz dodatkowy raz."
                },
                ["ru"] = new[]
                {
                    "Нанесите 2 ед. урона самому сильному противнику, затем повторите 3 раза.\nЗа каждую карту «Зелье Раффара Белого» на вашем кладбище повторите ещё один раз.",
                    "Усильте самого слабого союзника на 2 ед., затем повторите 3 раза.\nЗа каждую карту «Отвар из гигаскорпиона» на вашем кладбище повторите ещё один раз."
                }
            };
            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(localeRoots, localeRoot =>
            {
                Assert.All(expectedInfoByLanguage, expectedInfo =>
                {
                    var locale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{localeRoot}/{expectedInfo.Key}.json")));
                    Assert.Equal(expectedInfo.Value[0], locale.CardLocales["70041"].Info);
                    Assert.Equal(expectedInfo.Value[1], locale.CardLocales["70042"].Info);
                });
            });
        }

        [Fact]
        public void ActiveChoiceMenusUseLocalizedOptionKeys()
        {
            var expectedChoicesBySource = new Dictionary<string, string[]>
            {
                ["DIY/Expantion01/Monsters/DetlaffCrimsonCurse.cs"] = new[]
                {
                    "DetlaffCrimsonCurse_1_Boon", "DetlaffCrimsonCurse_2_Hazard"
                },
                ["DIY/NorthernRealms/Gold/PhilippaLodgeMistress.cs"] = new[]
                {
                    "PhilippaLodgeMistress_1_PlayMage", "PhilippaLodgeMistress_2_CreateSpell"
                },
                ["DIY/ScoiaTael/Gold/TheGreatOak.cs"] = new[]
                {
                    "TheGreatOak_1_Weaken", "TheGreatOak_2_Resurrect"
                },
                ["DIY/Skellige/Gold/Hammond.cs"] = new[]
                {
                    "Hammond_1_SpawnMachine", "Hammond_2_BoostMachines"
                },
                ["DIY/Skellige/Silver/AxelThreeEyes.cs"] = new[]
                {
                    "AxelThreeEyes_1_SpawnCrows", "AxelThreeEyes_2_CreateCrowEyes"
                },
                ["Monsters/Gold/WeavessIncantation.cs"] = new[]
                {
                    "WeavessIncantation_1_Strenghten", "WeavessIncantation_2_PlayRelict"
                },
                ["Neutral/Copper/Mardroeme.cs"] = new[]
                {
                    "Mardroeme_1_Strenghten", "Mardroeme_2_Weaken"
                },
                ["Neutral/Derive/ShupeKnight.cs"] = new[]
                {
                    "ShupeKnight_1_Strengthen", "ShupeKnight_2_Resilience",
                    "ShupeKnight_3_Duel", "ShupeKnight_4_Reset", "ShupeKnight_5_Destroy"
                },
                ["Neutral/Derive/ShupeHunter.cs"] = new[]
                {
                    "ShupeHunter_1_SingleDamage", "ShupeHunter_2_RepeatedDamage",
                    "ShupeHunter_3_Replay", "ShupeHunter_4_PlayFromDeck",
                    "ShupeHunter_5_ClearSky"
                },
                ["Neutral/Derive/ShupeMage.cs"] = new[]
                {
                    "ShupeMage_1_DrawCard", "ShupeMage_2_Charm", "ShupeMage_3_Hazard",
                    "ShupeMage_4_Damage", "ShupeMage_5_Special"
                },
                ["Neutral/Gold/Sihil.cs"] = new[]
                {
                    "Sihil_1_DamageOdd", "Sihil_2_DamageEven", "Sihil_3_PlayUnit"
                },
                ["Neutral/Silver/BlackBlood.cs"] = new[]
                {
                    "BlackBlood_1_CreateVampire", "BlackBlood_2_DestroyVampire"
                },
                ["Neutral/Silver/Mandrake.cs"] = new[]
                {
                    "Mandrake_1_Strenghten", "Mandrake_2_Weaken"
                },
                ["Nilfgaard/Gold/LethoKingslayer.cs"] = new[]
                {
                    "LethoKingslayer_1_Destroy", "LethoKingslayer_2_PlayTactic"
                },
                ["Nilfgaard/Silver/Cadaverine.cs"] = new[]
                {
                    "Cadaverine_1_DamegeCategory", "Cadaverine_2_DestroyNeutral"
                },
                ["NorthernRealms/Gold/Kiyan.cs"] = new[]
                {
                    "Kiyan_1_CreateAlchemy", "Kiyan_2_PlayItem"
                },
                ["NorthernRealms/Copper/Winch.cs"] = new[]
                {
                    "Winch_1_Resurect", "Winch_2_Boost"
                },
                ["NorthernRealms/Gold/RocheMerciless.cs"] = new[]
                {
                    "RocheMerciless_1_PlayTemeria", "RocheMerciless_2_DestroyAmbush"
                },
                ["ScoiaTael/Gold/IsengrimOutlaw.cs"] = new[]
                {
                    "IsengrimOutlaw_1_PlaySpecial", "IsengrimOutlaw_2_CreateElf"
                },
                ["ScoiaTael/Silver/MahakamHorn.cs"] = new[]
                {
                    "MahakamHorn_1_CreateDwarf", "MahakamHorn_2_Strenghten"
                },
                ["Skellige/Copper/BoneTalisman.cs"] = new[]
                {
                    "BoneTalisman_1_ResurectBeast", "BoneTalisman_2_Strenghten"
                },
                ["Skellige/Gold/Hym.cs"] = new[]
                {
                    "Hym_1_PlayCursed", "Hym_2_PlaySilver"
                },
                ["Neutral/Gold/GaunterODimm.cs"] = new[]
                {
                    "GaunterODimm_1_LowerThanSix", "GaunterODimm_2_EqualToSix",
                    "GaunterODimm_3_HigherThanSix"
                },
                ["Neutral/Gold/Aguara.cs"] = new[]
                {
                    "Aguara_1_BoostLowest", "Aguara_2_DamageHighest",
                    "Aguara_3_BoostHand", "Aguara_4_CharmElf"
                }
            };
            var cardEffectRoot =
                "src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects";
            Assert.All(expectedChoicesBySource, choiceSource =>
            {
                var source = File.ReadAllText(FindRepositoryFile(
                    $"{cardEffectRoot}/{choiceSource.Key}"));
                Assert.All(choiceSource.Value, key => Assert.Contains($"\"{key}\"", source));
            });

            var expectedKeys = expectedChoicesBySource
                .SelectMany(choiceSource => choiceSource.Value)
                .ToArray();
            Assert.Equal(61, expectedKeys.Length);
            Assert.Equal(61, expectedKeys.Distinct(StringComparer.Ordinal).Count());
            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            var menuTextsByLanguage = new Dictionary<string, Dictionary<string, string>>(
                StringComparer.Ordinal);
            Assert.All(localeRoots, localeRoot =>
            {
                Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
                {
                    var locale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{localeRoot}/{language}.json")));
                    Assert.All(expectedKeys, key =>
                    {
                        Assert.True(locale.MenuLocales.TryGetValue(key, out var text));
                        Assert.False(string.IsNullOrWhiteSpace(text));
                    });
                    Assert.All(expectedChoicesBySource.Values, optionKeys =>
                    {
                        var optionTexts = optionKeys
                            .Select(key => locale.MenuLocales[key])
                            .ToArray();
                        Assert.Equal(
                            optionTexts.Length,
                            optionTexts.Distinct(StringComparer.Ordinal).Count());
                    });
                    Assert.Contains("10", locale.MenuLocales["VandergriftSBlade_2_Damage"]);
                    Assert.DoesNotContain("9", locale.MenuLocales["VandergriftSBlade_2_Damage"]);
                    Assert.Contains("2", locale.MenuLocales["Cadaverine_1_DamegeCategory"]);
                    Assert.DoesNotContain("3", locale.MenuLocales["Cadaverine_1_DamegeCategory"]);

                    var currentTexts = expectedKeys.ToDictionary(
                        key => key,
                        key => locale.MenuLocales[key],
                        StringComparer.Ordinal);
                    if (menuTextsByLanguage.TryGetValue(language, out var canonicalTexts))
                    {
                        Assert.Equal(canonicalTexts, currentTexts);
                    }
                    else
                    {
                        menuTextsByLanguage[language] = currentTexts;
                    }
                });
            });

            var chineseLocale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile("src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));
            Assert.Contains("除自身外", chineseLocale.MenuLocales[
                "WeavessIncantation_1_Strenghten"]);
            Assert.Contains("食腐生物", chineseLocale.MenuLocales[
                "BlackBlood_1_CreateVampire"]);
            Assert.Contains("1点增益", chineseLocale.MenuLocales[
                "BlackBlood_1_CreateVampire"]);
            Assert.DoesNotContain("2点增益", chineseLocale.MenuLocales[
                "BlackBlood_1_CreateVampire"]);
            Assert.Contains("不高于自身", chineseLocale.MenuLocales[
                "RocheMerciless_1_PlayTemeria"]);
            Assert.Contains("起始牌组之外", chineseLocale.MenuLocales[
                "MahakamHorn_1_CreateDwarf"]);
            Assert.Contains("非间谍", chineseLocale.MenuLocales[
                "IsengrimOutlaw_2_CreateElf"]);
            Assert.Contains("非间谍", chineseLocale.MenuLocales[
                "Hym_2_PlaySilver"]);
            Assert.Contains("2张", chineseLocale.MenuLocales[
                "AxelThreeEyes_2_CreateCrowEyes"]);
            Assert.Contains("牌组底端", chineseLocale.MenuLocales[
                "AxelThreeEyes_2_CreateCrowEyes"]);
            Assert.Equal(
                "生成1张己方起始牌组之外的铜色“炼金”牌。",
                chineseLocale.MenuLocales["Kiyan_1_CreateAlchemy"]);
            Assert.Equal(
                "从牌组打出1张铜色/银色“道具”牌。",
                chineseLocale.MenuLocales["Kiyan_2_PlayItem"]);
        }

        [Fact]
        public void AugustSixthNilfgaardBatchMatchesRulesPoolAndLocales()
        {
            var restoredIds = new[]
            {
                "70004", "70012", "70103", "70111", "70115", "70123", "70127",
                "70150", "70151", "70152", "70153", "70165", "70174", "70184"
            };
            Assert.All(restoredIds, id =>
            {
                Assert.DoesNotContain(id, DiyAiCardPool.RetiredCardIds);
                Assert.True(DiyAiCardPool.IsUserDeckCard(id));
            });

            Assert.Equal(5, GwentMap.CardMap["34024"].Strength);
            Assert.Equal(7, GwentMap.CardMap[CardId.Hybrid].Strength);
            Assert.Contains("士兵”或“军官", GwentMap.CardMap["13044"].Info);
            Assert.Equal("暗杀", GwentMap.CardMap["32015"].Name);
            Assert.Contains("每当被己方揭示时", GwentMap.CardMap["33009"].Info);
            Assert.Contains("同排2个敌军", GwentMap.CardMap["33020"].Info);
            Assert.Contains("品质最低", GwentMap.CardMap["34004"].Info);
            Assert.Contains("原始同名牌", GwentMap.CardMap["70072"].Info);
            Assert.DoesNotContain("佚亡原始同名牌", GwentMap.CardMap["70072"].Info);
            Assert.Contains("随机隐匿1张铜色手牌", GwentMap.CardMap["70152"].Info);
            Assert.Contains("下回合开始时，吞噬右侧单位", GwentMap.CardMap[CardId.Hybrid].Info);
            Assert.Contains("本小局", GwentMap.CardMap["70184"].Info);
            Assert.Equal(
                "检视对方牌组，将其中1张牌置于底端，并改变它的锁定状态。",
                GwentMap.CardMap["32002"].Info);
            Assert.Equal(
                "对1个敌军单位造成8点无视护甲的伤害，再对1个敌军单位造成8点无视护甲的伤害。",
                GwentMap.CardMap["32015"].Info);
            Assert.Equal(
                "对1个敌军单位造成7点无视护甲的伤害，若其具有增益则变为造成10点无视护甲的伤害。",
                GwentMap.CardMap["70156"].Info);
            Assert.DoesNotContain(
                GwentMap.CardMap.Where(card => card.Key != CardId.Plumard && card.Key != CardId.FeastOfBlood).Select(card => card.Value),
                card => (card.Info ?? string.Empty).Contains("汲取", StringComparison.Ordinal));

            var masquerade = GwentMap.CardMap[CardId.Masquerade];
            Assert.Equal("化妆舞会", masquerade.Name);
            Assert.Equal(Group.Copper, masquerade.Group);
            Assert.Equal(Faction.Nilfgaard, masquerade.Faction);
            Assert.Equal(CardType.Special, masquerade.CardType);
            Assert.Contains(Categorie.Tactic, masquerade.Categories);
            Assert.Equal("d19930000", masquerade.CardArtsId);
            Assert.Contains(CardId.Masquerade, DiyAiCardPool.RetiredCardIds);
            Assert.True(masquerade.IsDerive);
            Assert.False(DiyAiCardPool.IsUserDeckCard(CardId.Masquerade));
            Assert.Equal(typeof(Masquerade), new GwentCardDataService().GetType(CardId.Masquerade));
            Assert.True(File.Exists(FindRepositoryFile(
                "src/Cynthia.Card/src/Cynthia.Card.Server/wwwroot/scale/d19930000.png")));

            Assert.All(GwentMap.CardMap.Values, card =>
            {
                Assert.DoesNotContain("（向上取整）", card.Info);
                Assert.DoesNotContain("（向下取整）", card.Info);
                Assert.DoesNotContain("说明", card.Info);
            });

            var halfSources = new Dictionary<string, string>
            {
                ["src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects/Nilfgaard/Copper/Spotter.cs"] = "(result.Single().Status.Strength + 1) / 2",
                ["src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects/NorthernRealms/Silver/VincentMeis.cs"] = "(damageint + 1) / 2",
                ["src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects/Skellige/Copper/AnCraiteWarcrier.cs"] = "target.Status.HealthStatus + 1) / 2",
                ["src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects/DIY/Skellige/Silver/KnutTheCallous.cs"] = "(DTarget.CardPoint() + 1) / 2",
                ["src/Cynthia.Card/src/Cynthia.Card.Common/CardEffects/DIY/ScoiaTael/Gold/TheGreatOak.cs"] = "(Dtarget.Status.Strength + 1) / 2",
            };
            Assert.All(halfSources, source => Assert.Contains(
                source.Value,
                File.ReadAllText(FindRepositoryFile(source.Key))));

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            var changedIds = new[]
            {
                "13044", "32002", "32015", "33009", "33020", "34004", "34021", "34024", "70062", "70072",
                "70103", "70132", "70145", "70148", "70152", "70156", "70168", "70170", "70174", "70176",
                "70183", "70184", "70193"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id => Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                }));
                Assert.All(new[]
                {
                    "Masquerade_ChangeGold", "Masquerade_ChangeSilver", "Masquerade_ChangeCopper"
                }, key => Assert.All(locales.Skip(1), locale =>
                    Assert.Equal(locales[0].MenuLocales[key], locale.MenuLocales[key])));
            });

            var chinese = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile("src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));
            Assert.All(changedIds, id =>
            {
                Assert.Equal(GwentMap.CardMap[id].Name, chinese.CardLocales[id].Name);
                Assert.Equal(GwentMap.CardMap[id].Info, chinese.CardLocales[id].Info);
            });
            Assert.All(localeRoots, root =>
            {
                var locale = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                    FindRepositoryFile($"{root}/cn.json")));
                Assert.DoesNotContain(
                    locale.CardLocales.Where(card => card.Key != CardId.Plumard && card.Key != CardId.FeastOfBlood).Select(card => card.Value),
                    card => (card.Info ?? string.Empty).Contains("汲取", StringComparison.Ordinal));
            });
        }

        [Fact]
        public void AugustSeventhFirstBatchMatchesRulesPoolAndLocales()
        {
            var restoredIds = new[]
            {
                "70017", "70024", "70033", "70050", "70076", "70077", "70078",
                "70086", "70094", "70095", "70101", "70104", "70118", "70126",
                "70130", "70141", "70142", "70143", "70144", "70163", "70188"
            };
            Assert.All(restoredIds, id =>
            {
                Assert.DoesNotContain(id, DiyAiCardPool.RetiredCardIds);
                Assert.True(DiyAiCardPool.IsUserDeckCard(id));
                Assert.False(GwentMap.CardMap[id].IsDerive);
            });

            Assert.Equal(7, GwentMap.CardMap["13012"].Strength);
            Assert.Equal("造成3、2、1点伤害。", GwentMap.CardMap["13012"].Info);
            Assert.Equal(10, GwentMap.CardMap["43003"].Strength);
            Assert.Contains(Categorie.Soldier, GwentMap.CardMap["43003"].Categories);
            Assert.Equal(5, GwentMap.CardMap["43015"].Strength);
            Assert.Equal(2, GwentMap.CardMap["43017"].Strength);
            Assert.Equal(7, GwentMap.CardMap["70076"].Strength);
            Assert.Equal(8, GwentMap.CardMap["70094"].Strength);
            Assert.Contains("一半", GwentMap.CardMap["70094"].Info);
            Assert.Equal(7, GwentMap.CardMap["70126"].Strength);
            Assert.Equal(7, GwentMap.CardMap["70130"].Strength);
            Assert.Equal(new[] { Categorie.Soldier }, GwentMap.CardMap["70101"].Categories);
            Assert.Contains("锁定状态", GwentMap.CardMap["70101"].Info);
            Assert.True(GwentMap.CardMap["70146"].IsCountdown);
            Assert.Equal(2, GwentMap.CardMap["70146"].Countdown);
            Assert.Contains("2回合后的回合开始时", GwentMap.CardMap["70146"].Info);
            Assert.Contains("随后将其治愈", GwentMap.CardMap["70152"].Info);
            Assert.False(GwentMap.CardMap["70163"].IsCountdown);
            Assert.DoesNotContain("生效3次", GwentMap.CardMap["70163"].Info);
            Assert.Contains("所有增益和护甲", GwentMap.CardMap["70179"].Info);
            Assert.DoesNotContain("生成并打出", GwentMap.CardMap["70188"].Info);

            var dataService = new GwentCardDataService();
            Assert.Equal(typeof(Myrgtabrakke), dataService.GetType("13012"));
            Assert.Equal(typeof(Roach), dataService.GetType("13001"));
            Assert.Equal(typeof(Ves), dataService.GetType("43002"));
            Assert.Equal(typeof(Trollololo), dataService.GetType("43003"));
            Assert.Equal(typeof(Winch), dataService.GetType("44033"));
            Assert.Equal(typeof(Gael), dataService.GetType("70146"));
            Assert.Equal(typeof(QueenCalanthe), dataService.GetType("70179"));
            Assert.Equal(typeof(Mantlet), dataService.GetType("70130"));
            Assert.Equal(typeof(ImmortalCavalry), dataService.GetType("70101"));

            var changedIds = new[]
            {
                "13001", "13012", "43002", "43003", "43015", "43017", "44025",
                "44033", "70076", "70094", "70101", "70126", "70130", "70146",
                "70152", "70163", "70179", "70188"
            };
            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id => Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                }));
            });

            var chinese = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile("src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));
            Assert.All(changedIds, id =>
            {
                Assert.Equal(GwentMap.CardMap[id].Name, chinese.CardLocales[id].Name);
                Assert.Equal(GwentMap.CardMap[id].Info, chinese.CardLocales[id].Info);
            });
        }

        [Fact]
        public void AugustEighthFirstBatchMatchesPoolMetadataAndLocales()
        {
            var restoredIds = new[]
            {
                "70019", "70020", "70021", "70043", "70044", "70054",
                "70097", "70098", "70100", "70109", "70114", "70117",
                "70122", "70137", "70138", "70139", "70140", "70167",
                "70173", "70175"
            };
            Assert.All(restoredIds, id =>
            {
                Assert.DoesNotContain(id, DiyAiCardPool.RetiredCardIds);
                Assert.True(DiyAiCardPool.IsUserDeckCard(id));
                Assert.False(GwentMap.CardMap[id].IsDerive);
            });

            Assert.Equal(6, GwentMap.CardMap["44016"].Strength);
            Assert.Equal(8, GwentMap.CardMap["70101"].Strength);
            Assert.Equal(9, GwentMap.CardMap["70098"].Strength);
            Assert.Equal(7, GwentMap.CardMap["70114"].Strength);
            Assert.Equal(6, GwentMap.CardMap["70122"].Strength);
            Assert.Equal(12, GwentMap.CardMap["70137"].Strength);
            Assert.Contains(Categorie.Treant, GwentMap.CardMap["70137"].Categories);
            Assert.Contains(Categorie.Treant, GwentMap.CardMap["70139"].Categories);
            Assert.Contains(Categorie.Cursed, GwentMap.CardMap["70185"].Categories);
            Assert.Contains(Categorie.Cursed, GwentMap.CardMap["70186"].Categories);
            Assert.Contains(Categorie.Cursed, GwentMap.CardMap["70187"].Categories);
            Assert.Equal("镜像", GwentMap.CardMap["70186"].Name);
            Assert.Equal("夜之妖灵", GwentMap.CardMap["70187"].Name);

            var dataService = new GwentCardDataService();
            Assert.Equal(typeof(VriheddSaboteur), dataService.GetType("70098"));
            Assert.Contains(Categorie.Dryad, GwentMap.CardMap["70100"].Categories);
            Assert.Equal(typeof(ForestWhisperer), dataService.GetType("70100"));
            Assert.Equal(typeof(BowDryad), dataService.GetType("70114"));
            Assert.Equal(typeof(DryadMatron), dataService.GetType("70122"));
            Assert.Equal(typeof(NoonWraith), dataService.GetType("70185"));
            Assert.Equal(typeof(NightWraith), dataService.GetType("70187"));

            var changedIds = new[]
            {
                "13001", "12016", "12017", "14025", "44001", "44016",
                "52012", "53020", "70054", "70097", "70098", "70100",
                "70101", "70114", "70122", "70139", "70167", "70185",
                "70186", "70187"
            };
            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(changedIds, id => Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[id].Name, locale.CardLocales[id].Name);
                    Assert.Equal(locales[0].CardLocales[id].Info, locale.CardLocales[id].Info);
                }));
            });

            var chinese = JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                FindRepositoryFile("src/Cynthia.Card/src/Cynthia.Card.Server/Locales/cn.json")));
            Assert.All(changedIds, id =>
            {
                Assert.Equal(GwentMap.CardMap[id].Name, chinese.CardLocales[id].Name);
                Assert.Equal(GwentMap.CardMap[id].Info, chinese.CardLocales[id].Info);
            });
        }

        [Fact]
        public void AugustEleventhThirdBatchMatchesMetadataLocalesAndChineseStyle()
        {
            var originalDraug = GwentMap.CardMap[CardId.Draug];
            var northernDraug = GwentMap.CardMap[CardId.NorthernRealmsDraug];
            Assert.True(DiyAiCardPool.IsUserDeckCard(CardId.NorthernRealmsDraug));
            Assert.Equal("战灵：北方领域", northernDraug.Name);
            Assert.Equal(Faction.NorthernRealms, northernDraug.Faction);
            Assert.Equal(originalDraug.Strength, northernDraug.Strength);
            Assert.Equal(originalDraug.Group, northernDraug.Group);
            Assert.Equal(originalDraug.CardUseInfo, northernDraug.CardUseInfo);
            Assert.Equal(originalDraug.CardType, northernDraug.CardType);
            Assert.Equal(originalDraug.IsDoomed, northernDraug.IsDoomed);
            Assert.Equal(originalDraug.IsCountdown, northernDraug.IsCountdown);
            Assert.Equal(originalDraug.Categories, northernDraug.Categories);
            Assert.Equal("选择墓场中至多8个单位，将其复活为战力为1的“战鬼”至同排。", northernDraug.Info);
            Assert.Equal(originalDraug.CardArtsId, northernDraug.CardArtsId);
            Assert.Equal(originalDraug.LinkedCards, northernDraug.LinkedCards);

            var assets = "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Addressables";
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Cards/13210100.png")));
            Assert.True(File.Exists(FindRepositoryFile($"{assets}/Miniatures/13210100_slot.png")));

            var dataService = new GwentCardDataService();
            Assert.Equal(typeof(NorthernRealmsDraug), dataService.GetType(CardId.NorthernRealmsDraug));
            Assert.Equal(typeof(Archgriffin), dataService.GetType(CardId.Archgriffin));

            var archgriffin = GwentMap.CardMap[CardId.Archgriffin];
            Assert.Equal(9, archgriffin.Strength);
            Assert.Equal(
                "移除所在排的灾厄。从对方墓场中将1张铜色单位牌移至己方墓场。",
                archgriffin.Info);

            var expectedMapInfo = new Dictionary<string, string>
            {
                [CardId.Operator] = "力竭。休战：选择己方手牌中的1张铜色单位牌，为双方手牌各添加1张其原始同名牌。",
                ["22007"] = "吞噬1个战力不高于7点的单位，将其战力变为自身增益。",
                ["34005"] = "对1名敌军单位造成2点伤害。\n己方回合内每出现1个敌军间谍单位，便在回合结束时对1个敌军单位造成2点伤害。",
                [CardId.Saesenthessis] = "获得等同于友军和手牌中“矮人”单位数量的增益；造成等同于友军和手牌中“精灵”单位数量的伤害。",
                [CardId.XavierMoran] = "增益自身等同于本小局打出的“矮人”单位牌的最强基础战力。",
                [CardId.Malena] = "伏击：2回合后的回合开始时：翻开，在战力不超过5点的铜色/银色敌军单位中魅惑最强的一个。",
                [CardId.WildBoarOfTheSea] = "回合结束时，使左侧单位获得1点强化，右侧单位受到1点伤害。5点护甲。",
                [CardId.Donar] = "改变1个单位的锁定状态。从对方墓场中将1张铜色单位牌移至己方墓场。",
                ["70077"] = "每4回合，在回合结束时对4个随机敌军单位造成2点伤害。打出时场上每有1个被锁定的单位，减少1次回合计数。",
                ["70086"] = "择一：从牌组中打出1张铜色/银色“法师”牌；生成1张铜色“法术”牌。",
                ["70095"] = "对1个战力低于自身的单位造成两者战力差值的伤害，或摧毁1个战力不低于自身的单位全部护甲。",
                [CardId.CrowClanDruid] = "生成1只“乌鸦”。每2回合结束时，若同排有“乌鸦”，重复此能力。",
                [CardId.Wisteria] = "选择2个单位，若为偶数战力，使其获得6点增益；若为奇数战力，对其造成6点伤害。",
                [CardId.Princess] = "生成1只熊。每回合开始时，将同排的1只熊变为狂暴的熊。",
                [CardId.DeadeyeAmbush] = "选择1个友军单位，将其上移1排并使其获得5点增益；选择1个敌军单位，将其移至敌方近战排并对其造成5点伤害。",
                [CardId.Albastra] = "生成左翼和右翼。在对方同排降下“刺骨冰霜”，每2回合开始时，重复此能力。若己方没有左右翼，摧毁自身。免疫。"
            };
            Assert.All(expectedMapInfo, pair => Assert.Equal(pair.Value, GwentMap.CardMap[pair.Key].Info));

            var localeRoots = new[]
            {
                "src/Cynthia.Card/src/Cynthia.Card.Server/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Resources/Locales",
                "src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/StreamingFile/Locales"
            };
            Assert.All(new[] { "cn", "en", "pl", "ru" }, language =>
            {
                var locales = localeRoots.Select(root =>
                    JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                        FindRepositoryFile($"{root}/{language}.json")))).ToArray();
                Assert.All(locales, locale => Assert.True(
                    locale.CardLocales.ContainsKey(CardId.NorthernRealmsDraug)));
                Assert.All(locales.Skip(1), locale =>
                {
                    Assert.Equal(locales[0].CardLocales[CardId.NorthernRealmsDraug].Name,
                        locale.CardLocales[CardId.NorthernRealmsDraug].Name);
                    Assert.Equal(locales[0].CardLocales[CardId.NorthernRealmsDraug].Info,
                        locale.CardLocales[CardId.NorthernRealmsDraug].Info);
                });
            });

            var chineseLocales = localeRoots.Select(root =>
                JsonConvert.DeserializeObject<GameLocale>(File.ReadAllText(
                    FindRepositoryFile($"{root}/cn.json")))).ToArray();
            Assert.All(chineseLocales.Skip(1), locale => Assert.All(chineseLocales[0].CardLocales, pair =>
                Assert.Equal(pair.Value.Info, locale.CardLocales[pair.Key].Info)));
            Assert.All(chineseLocales, locale => Assert.All(locale.CardLocales, pair =>
            {
                var card = pair.Value;
                if (string.IsNullOrEmpty(card.Info))
                {
                    return;
                }
                Assert.DoesNotContain("一张", card.Info);
                if (pair.Key != CardId.Gaetan)
                {
                    Assert.DoesNotContain("其他", card.Info);
                }
                Assert.DoesNotContain(",", card.Info);
                Assert.DoesNotContain(".", card.Info);
                Assert.DoesNotContain("。 ", card.Info);
                Assert.DoesNotContain("\n ", card.Info);
                Assert.Matches("[。！？…]）?$", card.Info); // A full-sentence parenthetical reminder may close last.
            }));
            Assert.All(GwentMap.CardMap, pair =>
            {
                var card = pair.Value;
                if (string.IsNullOrEmpty(card.Info))
                {
                    return;
                }
                Assert.DoesNotContain("一张", card.Info);
                if (pair.Key != CardId.Gaetan)
                {
                    Assert.DoesNotContain("其他", card.Info);
                }
                Assert.DoesNotContain(",", card.Info);
                Assert.DoesNotContain(".", card.Info);
                Assert.DoesNotContain("。 ", card.Info);
                Assert.DoesNotContain("\n ", card.Info);
                Assert.Matches("[。！？…]）?$", card.Info);
            });
        }

        private static string FindRepositoryFile(string relativePath)
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
                 directory != null;
                 directory = directory.Parent)
            {
                var candidate = Path.Combine(
                    directory.FullName,
                    relativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new FileNotFoundException($"Could not find repository file {relativePath}.");
        }

        private static int ReadBigEndianInt32(byte[] bytes, int offset)
        {
            return (bytes[offset] << 24) |
                   (bytes[offset + 1] << 16) |
                   (bytes[offset + 2] << 8) |
                   bytes[offset + 3];
        }

    }
}

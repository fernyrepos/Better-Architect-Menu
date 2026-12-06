using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;
using ArchitectIcons;
using MainTabWindow_Architect = RimWorld.MainTabWindow_Architect;
using System;

namespace BetterArchitect
{
    [StaticConstructorOnStartup]
    [HotSwappable]
    [HarmonyPatch(typeof(ArchitectCategoryTab), nameof(ArchitectCategoryTab.DesignationTabOnGUI))]
    public static class ArchitectCategoryTab_DesignationTabOnGUI_Patch
    {
        private static ArchitectCategoryTab currentArchitectCategoryTab;
        private static readonly Dictionary<DesignationCategoryDef, DesignationCategoryDef> selectedCategory = new Dictionary<DesignationCategoryDef, DesignationCategoryDef>();
        private static readonly Dictionary<DesignationCategoryDef, bool> categorySearchMatches = new Dictionary<DesignationCategoryDef, bool>();
        public static Vector2 leftPanelScrollPosition, designatorGridScrollPosition, ordersScrollPosition;
        private static DesignationCategoryDef lastMainCategory;
        private static DesignationCategoryDef lastSubCategory;
        private static string lastSearchText = "";
        private static int lastDrawFrame = -1;
        public static MaterialInfo selectedMaterial;
        private static List<DesignatorCategoryData> cachedRawDesignatorData = null;
        private static DesignationCategoryDef cachedRawDesignatorDataFor = null;

        // Cached floor designator lists — rebuilt only when cachedRawDesignatorDataFor changes.
        // The set of floor types in the menu never changes mid-session, so this is safe to hold
        // until the broader designator cache is invalidated (research, map change, etc.).
        private static List<Designator> cachedFloorSpecificDesignators = null;
        private static List<Designator> cachedFloorOrderDesignators = null;
        private static DesignationCategoryDef cachedFloorDesignatorsFor = null;

        // Cached material map and sorted list — rebuilt when floor designators change OR when
        // enough ticks have passed for map resource availability to have meaningfully changed.
        // 250 ticks (~4 seconds) matches the granularity of RimWorld's rare-tick events.
        private static Dictionary<MaterialInfo, List<Designator>> cachedFloorsByMaterial = null;
        private static List<MaterialInfo> cachedFloorMaterials = null;
        private static DesignationCategoryDef cachedMaterialsFor = null;
        private static int cachedMaterialsTick = -1;
        private const int MaterialCacheTickInterval = 250;

        public const float EditToolbarHeight = 28f;
        private const float EditToolbarVerticalPadding = 4f;
        private const float EditToolbarReservedHeight = EditToolbarHeight + EditToolbarVerticalPadding;
        internal static void InvalidateDesignatorDataCache()
        {
            cachedRawDesignatorData = null;
            cachedRawDesignatorDataFor = null;
            cachedFloorSpecificDesignators = null;
            cachedFloorOrderDesignators = null;
            cachedFloorDesignatorsFor = null;
            cachedFloorsByMaterial = null;
            cachedFloorMaterials = null;
            cachedMaterialsFor = null;
            cachedMaterialsTick = -1;
        }

        internal static void InvalidateResearchSensitiveCaches()
        {
            InvalidateDesignatorDataCache();
            cachedSortedDesignators.Clear();
            categorySearchMatches.Clear();
            lastSearchText = null;
            EditModeSelectionOverrides.ClearSelectionCache();
            DesignatorSearchCache.Invalidate();
        }

        public static void Reset()
        {
            selectedCategory.Clear();
            categorySearchMatches.Clear();
            cachedSortedDesignators.Clear();
            EditModeSelectionOverrides.ClearSelectionCache();
            InvalidateDesignatorDataCache();
            EditModeRuntime.InvalidateAllCaches();
            selectedMaterial = null;
            lastMainCategory = null;
            lastSubCategory = null;
            lastSearchText = "";
            lastDrawFrame = -1;
            leftPanelScrollPosition = designatorGridScrollPosition = ordersScrollPosition = Vector2.zero;
            currentArchitectCategoryTab = null;
            MysteryUnlockRuntime.Reset();
            BamDragDrop.Clear();
        }
        private struct SortCacheKey : IEquatable<SortCacheKey>
        {
            public readonly int DesignatorCount;
            public readonly SortBy SortBy;
            public readonly bool Ascending;
            public readonly string CategoryDefName;

            public SortCacheKey(List<Designator> designators, SortSettings settings, DesignationCategoryDef category)
            {
                DesignatorCount = designators.Count;
                SortBy = settings.SortBy;
                Ascending = settings.Ascending;
                CategoryDefName = category.defName;
            }

            public bool Equals(SortCacheKey other)
            {
                return DesignatorCount == other.DesignatorCount &&
                       SortBy == other.SortBy &&
                       Ascending == other.Ascending &&
                       CategoryDefName == other.CategoryDefName;
            }

            public override bool Equals(object obj)
            {
                return obj is SortCacheKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = 17;
                    hash = hash * 23 + DesignatorCount.GetHashCode();
                    hash = hash * 23 + SortBy.GetHashCode();
                    hash = hash * 23 + Ascending.GetHashCode();
                    hash = hash * 23 + (CategoryDefName?.GetHashCode() ?? 0);
                    return hash;
                }
            }

            public static bool operator ==(SortCacheKey a, SortCacheKey b)
            {
                return a.Equals(b);
            }

            public static bool operator !=(SortCacheKey a, SortCacheKey b)
            {
                return !(a == b);
            }
        }
        private static readonly Dictionary<SortCacheKey, List<Designator>> cachedSortedDesignators = new Dictionary<SortCacheKey, List<Designator>>();
        private static Color CategoryHighlightColor => Color.yellow;
        private static Color CategoryLowlightColor => Color.grey;

        internal static bool IsSpecialCategory(DesignationCategoryDef cat)
        {
            // Proxy defs (created for edit-mode overrides) have no modExtensions, so resolve
            // to the real def by defName before checking SpecialCategoryExtension.
            var sourceDef = DefDatabase<DesignationCategoryDef>.GetNamedSilentFail(cat.defName);
            return sourceDef == DefsOf.Orders ||
                   sourceDef == DesignationCategoryDefOf.Zone ||
                   sourceDef?.defName == "Blueprints" ||
                   sourceDef?.GetModExtension<SpecialCategoryExtension>() != null;
        }

        internal static bool IsBlueprintCategory(DesignationCategoryDef cat)
        {
            var sourceDef = DefDatabase<DesignationCategoryDef>.GetNamedSilentFail(cat.defName);
            return sourceDef?.defName == "Blueprints" || cat.defName == "Blueprints";
        }

        private static bool IsEditModeEnabledFor(DesignationCategoryDef category)
        {
            return BetterArchitectSettings.editMode && !IsBlueprintCategory(category);
        }

        private static List<Designator> GetUniqueDesignators(IEnumerable<Designator> source)
        {
            var unique = new List<Designator>();
            foreach (var d in source)
            {
                var existing = unique.FirstOrDefault(u => u.GroupsWith(d));
                if (existing != null)
                {
                    existing.MergeWith(d);
                }
                else
                {
                    unique.Add(d);
                }
            }
            return unique;
        }

        public static (List<Designator> buildables, List<Designator> orders) SeparateDesignatorsByType(IEnumerable<Designator> allDesignators, DesignationCategoryDef category)
        {
            var buildablesRaw = new List<Designator>();
            var ordersRaw = new List<Designator>();
            foreach (var designator in allDesignators)
            {
                if (designator is Designator_Build || (designator is Designator_Dropdown dd && dd.Elements.Any(e => e is Designator_Build)))
                {
                    buildablesRaw.Add(designator);
                }
                else
                {
                    ordersRaw.Add(designator);
                }
            }

            var buildables = GetUniqueDesignators(buildablesRaw);
            var orders = GetUniqueDesignators(ordersRaw);

            if (IsSpecialCategory(category))
            {
                buildables.AddRange(orders);
                orders.Clear();
            }
            return (buildables, orders);
        }

        public static bool Prefix(ArchitectCategoryTab __instance)
        {
            currentArchitectCategoryTab = __instance;
            if (BetterArchitectSettings.hideOnSelection && Find.DesignatorManager.SelectedDesignator != null)
            {
                if (Find.DesignatorManager.SelectedDesignator != null)
                {
                    Find.DesignatorManager.SelectedDesignator.DoExtraGuiControls(ExtensionMethods.LeftUIEdge, (float)(UI.screenHeight - 35) - ((MainTabWindow_Architect)MainButtonDefOf.Architect.TabWindow).WinHeight - 270f);
                }
                DoInfoBox(Find.DesignatorManager.SelectedDesignator);
                return false;
            }
            bool menuJustOpened = Time.frameCount - lastDrawFrame > 1;
            lastDrawFrame = Time.frameCount;
            if (menuJustOpened || lastMainCategory != __instance.def)
            {
                HandleMainCategoryChanged(__instance.def);
            }
            DrawBetterArchitectMenu(__instance);
            return false;
        }

        private static void HandleMainCategoryChanged(DesignationCategoryDef newMainCategory)
        {
            leftPanelScrollPosition = Vector2.zero;
            designatorGridScrollPosition = Vector2.zero;
            ordersScrollPosition = Vector2.zero;
            selectedMaterial = null;
            categorySearchMatches.Clear();
            lastSearchText = "";
            cachedSortedDesignators.Clear();
            EditModeSelectionOverrides.ClearSelectionCache();
            InvalidateDesignatorDataCache();
            lastMainCategory = newMainCategory;
            lastSubCategory = null;
        }

        private static void HandleSubCategoryChanged(DesignationCategoryDef newSubCategory)
        {
            designatorGridScrollPosition = Vector2.zero;
            ordersScrollPosition = Vector2.zero;
            cachedSortedDesignators.Clear();
            lastSubCategory = newSubCategory;
        }

        private static float measuredMenuHeight;
        private static float requiredMenuHeight;

        private static void ReportRequiredMenuHeight(float height)
        {
            if (height > requiredMenuHeight) requiredMenuHeight = height;
        }

        private static void DrawBetterArchitectMenu(ArchitectCategoryTab tab)
        {
            if (Find.DesignatorManager.SelectedDesignator != null)
            {
                Find.DesignatorManager.SelectedDesignator.DoExtraGuiControls(ExtensionMethods.LeftUIEdge, (float)(UI.screenHeight - 35) - ((MainTabWindow_Architect)MainButtonDefOf.Architect.TabWindow).WinHeight - 270f);
            }
            var menuHeight = BetterArchitectSettings.menuHeight;
            if (BetterArchitectSettings.fillBottomUp && measuredMenuHeight > 0f)
            {
                menuHeight = Mathf.Clamp(measuredMenuHeight, 120f, menuHeight);
            }
            requiredMenuHeight = 0f;
            var leftWidth = 200f;
            var ordersWidth = 175f;
            var gizmoSize = 75f;
            var gizmoSpacing = 5f;
            var availableWidth = ExtensionMethods.UIWidth - 195f - (((MainTabWindow_Architect)MainButtonDefOf.Architect.TabWindow).RequestedTabSize.x + 10f) - leftWidth - ordersWidth;
            var maxGizmosPerRow = Mathf.Max(1, Mathf.FloorToInt(availableWidth / (gizmoSize + gizmoSpacing)));
            var gizmosPerRow = ArchitectMenuResize.ResolveColumns(maxGizmosPerRow);
            var gridWidth = gizmosPerRow * (gizmoSize + gizmoSpacing) + gizmoSpacing + 11;
            var mainRect = new Rect(
                ((MainTabWindow_Architect)MainButtonDefOf.Architect.TabWindow).RequestedTabSize.x + 10f + ExtensionMethods.LeftUIEdge,
                UI.screenHeight - menuHeight - 35f,
                leftWidth + gridWidth + ordersWidth,
                menuHeight);
            var leftRect = new Rect(mainRect.x, mainRect.y + 20f, leftWidth, mainRect.height - 30f);
            var gridRect = new Rect(leftRect.xMax, mainRect.y, gridWidth, mainRect.height);
            var ordersRect = new Rect(gridRect.xMax, mainRect.y + 30f, ordersWidth, mainRect.height - 30f);
            ArchitectMenuResize.HandleInput(mainRect, leftWidth, ordersWidth, gizmoSize + gizmoSpacing, maxGizmosPerRow);
            var newColor = new Color(Color.white.r, Color.white.g, Color.white.b, 1f - BetterArchitectSettings.backgroundAlpha);
            Widgets.DrawWindowBackground(mainRect, newColor);
            if (cachedRawDesignatorData == null || cachedRawDesignatorDataFor != tab.def)
            {
                var allCats = DefDatabase<DesignationCategoryDef>.AllDefsListForReading
                    .Where(d => d.GetModExtension<NestedCategoryExtension>()?.parentCategory == tab.def).ToList();
                allCats.Add(tab.def);
                var freshData = new List<DesignatorCategoryData>();
                foreach (var cat in allCats)
                {
                    var allDesignators = VefHiddenDesignatorCache.FilterDesignators(cat.ResolvedAllowedDesignators).Where(d => d.Visible).OrderBy(d => d.Order).ToList();
                    var (buildables, orders) = SeparateDesignatorsByType(allDesignators, cat);
                    freshData.Add(new DesignatorCategoryData(cat, cat == tab.def, allDesignators, buildables, orders));
                }
                cachedRawDesignatorData = freshData;
                cachedRawDesignatorDataFor = tab.def;
            }
            var designatorDataList = new List<DesignatorCategoryData>(cachedRawDesignatorData);

            List<Designator> designatorsToDisplay;
            List<Designator> orderDesignators;
            DesignationCategoryDef category;

            if (tab.def == DesignationCategoryDefOf.Floors && BetterArchitectSettings.useSpecialFloorsTab)
            {
                Designator_Build_ProcessInput_Transpiler.shouldSkipFloatMenu = true;

                // Rebuild the floor designator lists only when the underlying designator data
                // has changed. Previously this ran unconditionally every frame, calling
                // GetUniqueDesignators (O(n²) via GroupsWith) and Except (O(n×m)) on the full
                // cross-category floor list each time.
                if (cachedFloorDesignatorsFor != cachedRawDesignatorDataFor)
                {
                    var floorSpecificDesignators = new List<Designator>();
                    var orderSpecificDesignators = new List<Designator>();

                    var rawFloorDesignators = new List<Designator>();
                    var floorsCatData = designatorDataList.FirstOrDefault(d => d.def == DesignationCategoryDefOf.Floors);
                    if (floorsCatData != null)
                    {
                        rawFloorDesignators.AddRange(floorsCatData.allDesignators);
                    }

                    var ordersSet = new HashSet<Designator>();
                    foreach (DesignatorCategoryData designatorCategoryData in designatorDataList)
                    {
                        if (designatorCategoryData.def == DesignationCategoryDefOf.Floors) continue;
                        ordersSet.Clear();
                        ordersSet.UnionWith(designatorCategoryData.orders);
                        foreach (var d in designatorCategoryData.allDesignators)
                            if (!ordersSet.Contains(d)) rawFloorDesignators.Add(d);
                    }

                    var uniqueFloorDesignators = GetUniqueDesignators(rawFloorDesignators);

                    foreach (var designator in uniqueFloorDesignators)
                    {
                        if (designator is Designator_Dropdown dropdown)
                        {
                            if (dropdown.Elements.OfType<Designator_Place>().Any(x => x.PlacingDef.designatorDropdown?.includeEyeDropperTool == true))
                            {
                                floorSpecificDesignators.Add(dropdown);
                            }
                            else
                            {
                                floorSpecificDesignators.AddRange(dropdown.Elements.OfType<Designator_Build>());
                            }
                        }
                        else if (designator is Designator_Build || designator is Designator_Place)
                        {
                            floorSpecificDesignators.Add(designator);
                        }
                        else
                        {
                            orderSpecificDesignators.Add(designator);
                        }
                    }

                    cachedFloorSpecificDesignators = floorSpecificDesignators;
                    cachedFloorOrderDesignators = orderSpecificDesignators;
                    cachedFloorDesignatorsFor = cachedRawDesignatorDataFor;
                }

                orderDesignators = cachedFloorOrderDesignators;
                designatorsToDisplay = DrawMaterialListForFloors(leftRect, cachedFloorSpecificDesignators);
                category = tab.def;
            }
            else
            {
                Designator_Build_ProcessInput_Transpiler.shouldSkipFloatMenu = false;
                var selectedCategory = HandleCategorySelection(leftRect, tab.def, designatorDataList);
                if (lastSubCategory?.defName != selectedCategory?.defName)
                {
                    HandleSubCategoryChanged(selectedCategory);
                }
                var selectedData = designatorDataList.FirstOrDefault(d => d.def == selectedCategory);
                category = selectedData.def;

                if (IsBlueprintCategory(category))
                {
                    var sourceDef = DefDatabase<DesignationCategoryDef>.GetNamedSilentFail(category.defName) ?? category;
                    var blueprintDesignators = sourceDef.ResolvedAllowedDesignators != null
                        ? VefHiddenDesignatorCache.FilterDesignators(sourceDef.ResolvedAllowedDesignators).Where(d => d.Visible).ToList()
                        : new List<Designator>();
                    var separated = SeparateDesignatorsByType(blueprintDesignators, sourceDef);
                    designatorsToDisplay = separated.buildables;
                    orderDesignators = separated.orders;
                    category = sourceDef;
                }
                else
                {
                    designatorsToDisplay = selectedData.buildables;
                    orderDesignators = selectedData.orders;
                }
            }

            var mouseoverGizmo = DrawDesignatorGrid(gridRect, category, designatorsToDisplay);
            var orderGizmo = DrawOrdersPanel(ordersRect, orderDesignators, category);
            if (orderGizmo != null) mouseoverGizmo = orderGizmo;
            DoInfoBox(mouseoverGizmo ?? Find.DesignatorManager.SelectedDesignator);
            ArchitectMenuResize.Draw();
            if (Event.current.type == EventType.MouseDown && Mouse.IsOver(mainRect)) Event.current.Use();
            measuredMenuHeight = requiredMenuHeight;
        }

        private static DesignationCategoryDef HandleCategorySelection(Rect rect, DesignationCategoryDef mainCat, List<DesignatorCategoryData> designatorDataList)
        {
            bool isEditModeEnabled = IsEditModeEnabledFor(mainCat);
            if (isEditModeEnabled)
            {
                rect.height -= EditToolbarReservedHeight;
            }

            if (!IsBlueprintCategory(mainCat))
            {
                EditModeSelectionOverrides.Apply(mainCat, designatorDataList);
            }
            var allCategories = designatorDataList.Select(d => d.def).ToList();
            DesignationCategoryDef currentSelection = null;
            if (BetterArchitectSettings.rememberSubcategory || lastMainCategory == mainCat)
            {
                selectedCategory.TryGetValue(mainCat, out currentSelection);
            }
            string currentSearchText = currentArchitectCategoryTab?.quickSearchFilter?.Active == true ? currentArchitectCategoryTab.quickSearchFilter.Text : "";
            if (currentSearchText != lastSearchText || lastMainCategory != mainCat)
            {
                lastSearchText = currentSearchText;
                lastMainCategory = mainCat;
                categorySearchMatches.Clear();
                foreach (var cat in allCategories)
                {
                    bool hasSearchMatches = false;
                    if (currentArchitectCategoryTab?.quickSearchFilter?.Active == true)
                    {
                        var categoryData = designatorDataList.FirstOrDefault(d => d.def == cat);
                        if (categoryData != null)
                        {
                            hasSearchMatches = categoryData.allDesignators.Any(MatchesSearch);
                        }
                    }
                    categorySearchMatches[cat] = hasSearchMatches;
                }
                if (currentArchitectCategoryTab?.quickSearchFilter?.Active == true)
                {
                    if (currentSelection != null)
                    {
                        categorySearchMatches.TryGetValue(currentSelection, out bool selectedHasMatches);
                        if (!selectedHasMatches)
                        {
                            var newSelection = allCategories.FirstOrDefault(c => c != null && categorySearchMatches.TryGetValue(c, out var hasMatch) && hasMatch);
                            if (newSelection != null)
                            {
                                currentSelection = newSelection;
                                if (mainCat != null)
                                {
                                    selectedCategory[mainCat] = newSelection;
                                }
                            }
                        }
                    }
                }
            }
            
            var mainCategoryData = designatorDataList.FirstOrDefault(d => d.def == mainCat);
            var mainCategoryHasDesignators = mainCategoryData != null && mainCategoryData.buildables.Any(x => x is Designator_Place || x is Designator_Dropdown);
            var subCategories = allCategories.Where(c => c != mainCat).ToList();
            var filteredSubCategories = new List<DesignationCategoryDef>();

            foreach (var cat in subCategories)
            {
                if (IsSpecialCategory(cat))
                {
                    filteredSubCategories.Add(cat);
                }
                else
                {
                    var categoryData = designatorDataList.FirstOrDefault(d => d.def == cat);
                    var showForEditing = isEditModeEnabled &&
                        EditModeSelectionOverrides.IsCurrentParentChildVisible(cat.defName);
                    if (HasVisibleBuildables(categoryData) || showForEditing)
                    {
                        filteredSubCategories.Add(cat);
                    }
                }
            }

            filteredSubCategories = filteredSubCategories.OrderByDescending(cat => cat.order).ToList();
            bool shouldHideMoreCategory = false;
            if (filteredSubCategories.Any())
            {
                bool subCategoriesHaveBuildings = filteredSubCategories.Any(cat =>
                {
                    if (IsSpecialCategory(cat)) return true;
                    var categoryData = designatorDataList.FirstOrDefault(d => d.def == cat);
                    return HasVisibleBuildables(categoryData);
                });

                shouldHideMoreCategory = subCategoriesHaveBuildings && !mainCategoryHasDesignators;
            }
            var displayCategories = new List<DesignationCategoryDef>();
            displayCategories.AddRange(filteredSubCategories);
            if (!shouldHideMoreCategory) displayCategories.Add(mainCat);
            // Only a listed section can stay selected: one with nothing visible to build is left out of the list.
            if (currentSelection == null || !displayCategories.Contains(currentSelection))
            {
                // Proxy defs are recreated on cache invalidation, so the stored reference may be stale.
                // Try to re-resolve by defName before falling back to the default first category.
                var matchByName = currentSelection != null
                    ? displayCategories.FirstOrDefault(c => c.defName == currentSelection.defName)
                    : null;
                if (matchByName != null)
                {
                    currentSelection = matchByName;
                }
                else if (displayCategories.Any())
                {
                    currentSelection = displayCategories.First();
                }
                else
                {
                    currentSelection = mainCat;
                }
                if (mainCat != null)
                {
                    selectedCategory[mainCat] = currentSelection;
                }
            }
            
            var outRect = rect.ContractedBy(10f);
            var viewRect = new Rect(0, 0, outRect.width - 16f, GetCategoryViewHeight(displayCategories.Count));
            var bottomUp = BetterArchitectSettings.fillBottomUp && !isEditModeEnabled;
            ReportRequiredMenuHeight(viewRect.height + 50f);
            outRect = AnchorToBottom(outRect, viewRect.height, bottomUp);
            HandleScrollBar(outRect, viewRect, ref leftPanelScrollPosition);

            if (isEditModeEnabled)
            {
                CategoryEditControlsDrawer.TryHandleCategoryDrag(outRect, viewRect.width, displayCategories, mainCat, leftPanelScrollPosition);
            }

            Widgets.BeginScrollView(outRect, ref leftPanelScrollPosition, viewRect);
            float curY = 0;

            for (int catIndex = 0; catIndex < displayCategories.Count; catIndex++)
            {
                var cat = displayCategories[bottomUp ? displayCategories.Count - 1 - catIndex : catIndex];
                var rowRect = new Rect(0, curY, viewRect.width, 36);
                bool isSelected = currentSelection == cat;
                bool categoryHasSearchMatches = false;
                if (cat != null)
                {
                    categorySearchMatches.TryGetValue(cat, out categoryHasSearchMatches);
                }
                DrawOptionBackground(rowRect, isSelected, categoryHasSearchMatches, !categoryHasSearchMatches && currentArchitectCategoryTab?.quickSearchFilter?.Active == true);
                if (Widgets.ButtonInvisible(rowRect))
                {
                    if (!isSelected) SoundDefOf.Tick_High.PlayOneShotOnCamera();
                    if (mainCat != null && cat != null)
                    {
                        selectedCategory[mainCat] = cat;
                    }
                    currentSelection = cat;
                }
                string label = cat.LabelCap;
                Texture2D icon = ArchitectIcons.Resources.FindArchitectTabCategoryIcon(cat.defName);
                if (cat == mainCat && filteredSubCategories.Any())
                {
                    label = "BA.More".Translate();
                    icon = ArchitectIcons.Resources.FindArchitectTabCategoryIcon(mainCat.defName);
                }

                var iconRect = new Rect(rowRect.x + 4f, rowRect.y + 8f, 20f, 20f);
                if (icon != null) Widgets.DrawTextureFitted(iconRect, icon, 1f);
                Text.Font = GameFont.Small;
                var labelRect = new Rect(iconRect.xMax + 8f, rowRect.y, rowRect.width - iconRect.width - 16f, rowRect.height);


                Text.Anchor = TextAnchor.MiddleLeft; Widgets.Label(labelRect, label); Text.Anchor = TextAnchor.UpperLeft;
                if (MysteryUnlockRuntime.Active)
                {
                    MysteryUnlockRuntime.DrawPendingMarker(rowRect, cat?.defName, designatorDataList.FirstOrDefault(d => d.def == cat)?.buildables);
                }
                curY += rowRect.height + 5;
            }
            Widgets.EndScrollView();

            if (isEditModeEnabled)
            {
                CategoryEditControlsDrawer.DrawCategoryDropHighlight(outRect, viewRect.width, displayCategories, leftPanelScrollPosition);
                CategoryEditControlsDrawer.DrawCategoryGhost();
                CategoryEditControlsDrawer.DrawCategoryEditControls(rect, mainCat, currentSelection);
            }

            return currentSelection;
        }

        private static bool HasVisibleBuildables(DesignatorCategoryData categoryData)
        {
            if (categoryData == null) return false;
            return categoryData.buildables.Any(x => x is Designator_Place || x is Designator_Dropdown);
        }

        private static List<Designator> DrawMaterialListForFloors(Rect rect, List<Designator> allFloorDesignators)
        {
            // Rebuild the material map only when the floor designator set has changed OR when
            // the tick bucket advances (~4 s), so listerThings availability stays roughly current.
            // Previously this rebuilt the full dictionary every frame, calling
            // PopulateMaterials -> GetFloorCosts -> DefDatabase.AllDefs scan + listerThings.ThingsOfDef
            // for every material of every floor designator on every frame.
            int tickBucket = GenTicks.TicksGame / MaterialCacheTickInterval;
            if (cachedFloorsByMaterial == null
                || cachedMaterialsFor != cachedFloorDesignatorsFor
                || cachedMaterialsTick != tickBucket)
            {
                var floorsByMaterial = new Dictionary<MaterialInfo, List<Designator>>();
                var freeKey = new MaterialInfo("BA.Free".Translate(), Assets.FreeIcon, Color.white, null);
                foreach (var designator in allFloorDesignators) PopulateMaterials(floorsByMaterial, freeKey, designator);
                cachedFloorsByMaterial = floorsByMaterial;
                cachedFloorMaterials = floorsByMaterial.Keys
                    .OrderBy(m => m.def == null ? 5 : (m.def.stuffProps?.categories?.Contains(StuffCategoryDefOf.Woody) == true ? 1 : (m.def.stuffProps?.categories?.Contains(StuffCategoryDefOf.Metallic) == true ? 2 : (m.def.stuffProps?.categories?.Contains(StuffCategoryDefOf.Stony) == true ? 3 : 4))))
                    .ThenByDescending(m => m.def?.stuffProps?.commonality ?? float.PositiveInfinity).ThenBy(m => m.def?.BaseMarketValue ?? 0).ToList();
                cachedMaterialsFor = cachedFloorDesignatorsFor;
                cachedMaterialsTick = tickBucket;
            }
            var materials = cachedFloorMaterials;
            if ((selectedMaterial == null || !materials.Contains(selectedMaterial)) && materials.Any()) selectedMaterial = materials.First();
            var outRect = rect.ContractedBy(10f);
            var viewRect = new Rect(0, 0, outRect.width - 16f, GetCategoryViewHeight(materials.Count));
            var bottomUp = BetterArchitectSettings.fillBottomUp;
            ReportRequiredMenuHeight(viewRect.height + 50f);
            outRect = AnchorToBottom(outRect, viewRect.height, bottomUp);
            HandleScrollBar(outRect, viewRect, ref leftPanelScrollPosition);
            Widgets.BeginScrollView(outRect, ref leftPanelScrollPosition, viewRect);
            float curY = 0;
            for (int materialIndex = 0; materialIndex < materials.Count; materialIndex++)
            {
                var material = materials[bottomUp ? materials.Count - 1 - materialIndex : materialIndex];
                var rowRect = new Rect(0, curY, viewRect.width, 36);
                bool materialMatchesSearch = false;
                if (currentArchitectCategoryTab?.quickSearchFilter?.Active == true)
                {
                    materialMatchesSearch = currentArchitectCategoryTab.quickSearchFilter.Matches(material.label);
                }

                DrawOptionBackground(rowRect, selectedMaterial?.def == material.def, materialMatchesSearch, !materialMatchesSearch && currentArchitectCategoryTab?.quickSearchFilter?.Active == true);
                MouseoverSounds.DoRegion(rowRect);
                var iconRect = new Rect(rowRect.x + 4f, rowRect.y + 8f, 24f, 24f);
                GUI.color = material.color;
                Widgets.DrawTextureFitted(iconRect, material.icon, 1f);
                GUI.color = Color.white;
                Text.Font = GameFont.Small;
                var labelRect = new Rect(iconRect.xMax + 8f, rowRect.y, rowRect.width - iconRect.width - 16f, rowRect.height);
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(labelRect, material.label);
                Text.Anchor = TextAnchor.UpperLeft;
                if (Widgets.ButtonInvisible(rowRect))
                {
                    selectedMaterial = material;
                    ClearSortCache();
                }
                curY += rowRect.height + 5;
            }
            Widgets.EndScrollView();
            var result = (selectedMaterial != null && cachedFloorsByMaterial.ContainsKey(selectedMaterial)) ? cachedFloorsByMaterial[selectedMaterial] : new List<Designator>();
            if (selectedMaterial?.def != null)
            {
                foreach (var designator in result)
                {
                    if (designator is Designator_Build buildDesignator && buildDesignator.entDef is ThingDef thingDef && thingDef.MadeFromStuff)
                    {
                        buildDesignator.SetStuffDef(selectedMaterial.def);
                    }
                }
            }
            return result;
        }

        private static Designator DrawDesignatorGrid(Rect rect, DesignationCategoryDef category, List<Designator> designators)
        {
            designators = VefHiddenDesignatorCache.FilterDesignatorsToList(designators);
            if (!BetterArchitectSettings.sortSettingsPerCategory.ContainsKey(category.defName)) BetterArchitectSettings.sortSettingsPerCategory[category.defName] = new SortSettings();
            bool isEditModeEnabled = IsEditModeEnabledFor(category);

            if (isEditModeEnabled)
            {
                BetterArchitectSettings.groupModePerCategory[category.defName] = (int)GroupMode.None;
                BetterArchitectSettings.sortSettingsPerCategory[category.defName].SortBy = SortBy.Default;
            }

            var viewControlsRect = new Rect(rect.xMax - 100f, rect.y, 235f, 28f);
            DrawViewControls(viewControlsRect, category, designators);
            if (MysteryUnlockRuntime.Active)
            {
                MysteryUnlockRuntime.DrawRevealAllButton(new Rect(rect.x, rect.y, rect.width, 28f), designators);
            }
            var settings = BetterArchitectSettings.sortSettingsPerCategory[category.defName];
            SortDesignators(designators, settings, category);
            var outRect = new Rect(rect.x, rect.y + 30f, rect.width, rect.height - 30f);
            if (designators.NullOrEmpty())
            {
                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.MiddleCenter;
                var message = "BA.NothingAvailableToBuild".Translate();
                var textSize = Text.CalcSize(message);
                var messageRect = new Rect(
                    outRect.x + (outRect.width - textSize.x) / 2,
                    outRect.y + (outRect.height - textSize.y) / 2,
                    textSize.x,
                    textSize.y
                );
                Widgets.Label(messageRect, message);
                Text.Anchor = TextAnchor.UpperLeft;
                Text.Font = GameFont.Small;
                return null;
            }

            var groupMode = GetEffectiveGroupModeFor(category, designators);
            if (groupMode == GroupMode.None) return DrawFlatGrid(outRect, designators, category);
            return DrawGroupedGrid(outRect, BuildDesignatorGroups(designators, groupMode));
        }

        private static int LayoutRow(int index, int perRow, int rowCount, bool bottomUp)
        {
            var row = index / perRow;
            return bottomUp ? rowCount - 1 - row : row;
        }

        private static Rect AnchorToBottom(Rect rect, float contentHeight, bool bottomUp)
        {
            if (!bottomUp) return rect;
            var fitted = Mathf.Min(rect.height, contentHeight);
            return new Rect(rect.x, rect.yMax - fitted, rect.width, fitted);
        }

        private static Designator DrawFlatGrid(Rect rect, List<Designator> designators, DesignationCategoryDef category)
        {
            bool isEditModeEnabled = IsEditModeEnabledFor(category);
            if (isEditModeEnabled)
            {
                Bam_InlineDesignatorEditor.TryHandleOverlayInput(rect, designators, designatorGridScrollPosition, false, category);
            }
            
            var gizmoSize = 75f;
            var gizmoSpacing = 5f;
            var availableWidth = rect.width - 16f;
            var gizmosPerRow = Mathf.Max(1, Mathf.FloorToInt(availableWidth / (gizmoSize + gizmoSpacing)));
            var rowCount = Mathf.CeilToInt((float)designators.Count / gizmosPerRow);
            var rowHeight = gizmoSize + gizmoSpacing + 5f;
            var bottomUp = BetterArchitectSettings.fillBottomUp && !isEditModeEnabled;
            var viewRect = new Rect(0, 0, rect.width - 16f, rowCount * rowHeight).ExpandedBy(3f);
            viewRect.x += 1f;
            viewRect.width -= 7f;
            ReportRequiredMenuHeight(viewRect.height + 30f);
            rect = AnchorToBottom(rect, viewRect.height, bottomUp);
            Designator mouseoverGizmo = null;
            Designator interactedGizmo = null;
            Designator floatMenuGizmo = null;
            Event interactedEvent = null;
            HandleScrollBar(rect, viewRect, ref designatorGridScrollPosition);
            Widgets.BeginScrollView(rect, ref designatorGridScrollPosition, viewRect);
            GizmoGridDrawer.drawnHotKeys.Clear();
            
            for (int i = 0; i < designators.Count; i++)
            {
                int row = LayoutRow(i, gizmosPerRow, rowCount, bottomUp);
                int col = i % gizmosPerRow;
                var designator = designators[i];
                var parms = new GizmoRenderParms
                {
                    highLight = ShouldHighLightGizmo(designator),
                    lowLight = ShouldLowLightGizmo(designator),
                    isFirst = i == 0,
                    multipleSelected = false
                };

                var gizmoPosition = new Vector2(col * (gizmoSize + gizmoSpacing), row * rowHeight);
                if (MysteryUnlockRuntime.Active && MysteryUnlockRuntime.DrawInsteadOfGizmo(gizmoPosition, gizmoSize, designator, parms))
                {
                    continue;
                }

                var result = designator.GizmoOnGUI(gizmoPosition, gizmoSize, parms);
                ProcessGizmoResult(result, designator, ref mouseoverGizmo, ref interactedGizmo, ref floatMenuGizmo, ref interactedEvent);
            }
            if (BetterArchitectSettings.debugShowUiOrder)
            {
                DebugUiOrderOverlay.DrawBadges(designators, Vector2.zero, gizmosPerRow, gizmoSize, gizmoSpacing, rowHeight, rowCount, bottomUp);
            }
            ProcessGizmoInteractions(interactedGizmo, floatMenuGizmo, interactedEvent);
            
            Widgets.EndScrollView();

            if (isEditModeEnabled)
            {
                Bam_InlineDesignatorEditor.DrawGridOverlay(rect, designators, designatorGridScrollPosition, false, category);
            }

            return mouseoverGizmo;
        }

        private static Designator DrawGroupedGrid(Rect rect, List<DesignatorGroup> groupedDesignators)
        {
            var gizmoSize = 75f;
            var gizmoSpacing = 5f;
            var rowHeight = gizmoSize + gizmoSpacing + 5f;
            var viewRectWidth = rect.width - 16f;
            var gizmosPerRow = Mathf.Max(1, Mathf.FloorToInt(viewRectWidth / (gizmoSize + gizmoSpacing)));
            var bottomUp = BetterArchitectSettings.fillBottomUp;

            float totalHeight = 0f;
            foreach (var group in groupedDesignators)
            {
                totalHeight += 28f;
                var groupItems = group.Items;
                int rowCount = Mathf.CeilToInt((float)groupItems.Count / gizmosPerRow);
                totalHeight += rowCount * rowHeight + gizmoSpacing;
            }

            var viewRect = new Rect(0, 0, viewRectWidth, totalHeight);
            viewRect.x -= 3f;
            ReportRequiredMenuHeight(totalHeight + 30f);
            rect = AnchorToBottom(rect, totalHeight, bottomUp);
            Designator mouseoverGizmo = null;
            Designator interactedGizmo = null;
            Designator floatMenuGizmo = null;
            Event interactedEvent = null;
            float currentY = 0;
            HandleScrollBar(rect, viewRect, ref designatorGridScrollPosition);
            Widgets.BeginScrollView(rect, ref designatorGridScrollPosition, viewRect);
            GizmoGridDrawer.drawnHotKeys.Clear();
            
            foreach (var group in groupedDesignators)
            {
                var headerRect = new Rect(0, currentY, viewRect.width, 24f);
                GUI.color = group.Color;
                Widgets.Label(headerRect, group.Label);
                GUI.color = Color.white;
                currentY += 20;
                Widgets.DrawLineHorizontal(0, currentY, viewRect.width);
                currentY += 10;
                var groupItems = group.Items;
                int rowCount = Mathf.CeilToInt((float)groupItems.Count / gizmosPerRow);
                for (int i = 0; i < groupItems.Count; i++)
                {
                    int row = LayoutRow(i, gizmosPerRow, rowCount, bottomUp);
                    int col = i % gizmosPerRow;
                    var designator = groupItems[i];
                    var parms = new GizmoRenderParms
                    {
                        highLight = ShouldHighLightGizmo(designator),
                        lowLight = ShouldLowLightGizmo(designator),
                        isFirst = i == 0,
                        multipleSelected = false
                    };

                    var gizmoPosition = new Vector2(col * (gizmoSize + gizmoSpacing), currentY + row * rowHeight);
                    if (MysteryUnlockRuntime.Active && MysteryUnlockRuntime.DrawInsteadOfGizmo(gizmoPosition, gizmoSize, designator, parms))
                    {
                        continue;
                    }

                    var result = designator.GizmoOnGUI(gizmoPosition, gizmoSize, parms);
                    ProcessGizmoResult(result, designator, ref mouseoverGizmo, ref interactedGizmo, ref floatMenuGizmo, ref interactedEvent);
                }
                if (BetterArchitectSettings.debugShowUiOrder)
                {
                    DebugUiOrderOverlay.DrawBadges(groupItems, new Vector2(0f, currentY), gizmosPerRow, gizmoSize, gizmoSpacing, rowHeight, rowCount, bottomUp);
                }
                currentY += rowCount * rowHeight + gizmoSpacing;
            }
            ProcessGizmoInteractions(interactedGizmo, floatMenuGizmo, interactedEvent);
            
            Widgets.EndScrollView();
            return mouseoverGizmo;
        }

        private static readonly string[] ConsideredLabelKeys = { "BA.ConsideredFine", "BA.ConsideredNormal", "BA.GroupOther" };

        private static GroupMode GetGroupModeFor(DesignationCategoryDef category)
        {
            return BetterArchitectSettings.groupModePerCategory.TryGetValue(category.defName, out var mode)
                ? (GroupMode)mode
                : GroupMode.None;
        }

        // "Considered" only makes sense for terrain, and only when Royalty is active (it adds the FineFloor tag).
        private static bool CanGroupByConsidered(List<Designator> designators)
        {
            return ModsConfig.IsActive("Ludeon.Rimworld.Royalty") && designators.Any(d => GetBuildableDefFrom(d) is TerrainDef);
        }

        // A saved mode can stop applying (e.g. Royalty got disabled), so fall back to no grouping in that case.
        private static GroupMode GetEffectiveGroupModeFor(DesignationCategoryDef category, List<Designator> designators)
        {
            var mode = GetGroupModeFor(category);
            if (mode == GroupMode.Considered && !CanGroupByConsidered(designators)) return GroupMode.None;
            return mode;
        }

        private static List<FloatMenuOption> BuildGroupMenuOptions(DesignationCategoryDef category, List<Designator> designators)
        {
            var options = new List<FloatMenuOption>
            {
                new FloatMenuOption("BA.GroupNone".Translate(), () => SetGroupModeFor(category, GroupMode.None)),
                new FloatMenuOption("BA.GroupByTechLevel".Translate(), () => SetGroupModeFor(category, GroupMode.TechLevel)),
                new FloatMenuOption("BA.GroupByMod".Translate(), () => SetGroupModeFor(category, GroupMode.Mod)),
            };
            if (CanGroupByConsidered(designators))
            {
                options.Add(new FloatMenuOption("BA.GroupByConsidered".Translate(), () => SetGroupModeFor(category, GroupMode.Considered)));
            }
            return options;
        }

        private static void SetGroupModeFor(DesignationCategoryDef category, GroupMode mode)
        {
            BetterArchitectSettings.groupModePerCategory[category.defName] = (int)mode;
            BetterArchitectSettings.Save();
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
        }

        // Splits designators into the labelled sections the grouped grid draws.
        private static List<DesignatorGroup> BuildDesignatorGroups(List<Designator> designators, GroupMode mode)
        {
            switch (mode)
            {
                case GroupMode.TechLevel:
                    return designators.GroupBy(GetTechLevelFor)
                        .OrderByDescending(g => (int)g.Key)
                        .Select(g => new DesignatorGroup
                        {
                            Label = g.Key.ToStringHuman().CapitalizeFirst(),
                            Color = GetColorFor(g.Key),
                            Items = g.ToList()
                        }).ToList();
                case GroupMode.Mod:
                    return designators.GroupBy(GetModNameFor)
                        .OrderBy(g => g.Key == "Core" ? 0 : 1)
                        .ThenBy(g => g.Key)
                        .Select(g => new DesignatorGroup { Label = g.Key, Items = g.ToList() })
                        .ToList();
                case GroupMode.Considered:
                    return designators.GroupBy(GetConsideredIndex)
                        .OrderBy(g => g.Key)
                        .Select(g => new DesignatorGroup
                        {
                            Label = ConsideredLabelKeys[g.Key].Translate(),
                            Color = g.Key == 0 ? new Color(1f, 0.9f, 0.6f) : Color.white,
                            Items = g.ToList()
                        }).ToList();
                default:
                    return new List<DesignatorGroup> { new DesignatorGroup { Items = designators } };
            }
        }

        // Name of the mod that added the buildable, e.g. "Core", "Royalty", or the mod's own name.
        private static string GetModNameFor(Designator d)
        {
            var mod = GetBuildableDefFrom(d)?.modContentPack;
            return mod?.Name ?? "BA.GroupOther".Translate();
        }

        // 0 = Fine (FineFloor tag), 1 = Normal (Floor tag), 2 = anything else.
        private static int GetConsideredIndex(Designator d)
        {
            if (GetBuildableDefFrom(d) is TerrainDef terrain && terrain.tags != null)
            {
                if (terrain.tags.Contains("FineFloor")) return 0;
                if (terrain.tags.Contains("Floor")) return 1;
            }
            return 2;
        }

        private static void DrawViewControls(Rect rect, DesignationCategoryDef category, List<Designator> designators)
        {
            var groupButtonRect = new Rect(rect.x, rect.y, rect.height, rect.height).ExpandedBy(-4f);
            var sortButtonRect = new Rect(groupButtonRect.xMax + 4f, rect.y + 4f, groupButtonRect.height, groupButtonRect.height).ExpandedBy(2f);
            var toggleRect = new Rect(sortButtonRect.xMax + 4f, rect.y + 4f, groupButtonRect.height, groupButtonRect.height).ExpandedBy(2f);
            bool isBlueprintCategory = IsBlueprintCategory(category);
            bool isEditModeEnabled = IsEditModeEnabledFor(category);
            var groupMode = GetEffectiveGroupModeFor(category, designators);
            if (Widgets.ButtonImage(groupButtonRect, Assets.GroupingIcon))
            {
                Find.WindowStack.Add(new FloatMenu(BuildGroupMenuOptions(category, designators)));
            }
            if (groupMode != GroupMode.None) Widgets.DrawHighlight(groupButtonRect);
            TooltipHandler.TipRegion(groupButtonRect, "BA.GroupByTooltip".Translate());

            if (!BetterArchitectSettings.sortSettingsPerCategory.ContainsKey(category.defName)) BetterArchitectSettings.sortSettingsPerCategory[category.defName] = new SortSettings();
            var settings = BetterArchitectSettings.sortSettingsPerCategory[category.defName];
            if (Widgets.ButtonImage(sortButtonRect, Assets.SortType))
            {
                var availableSortOptions = Enum.GetValues(typeof(SortBy)).Cast<SortBy>().Where(sortBy =>
                {
                    if (sortBy == SortBy.Default || sortBy == SortBy.Label) return true;
                    var values = designators.Select(d => GetSortValueFor(d, sortBy)).ToList();
                    if (values.All(v => v == null) || values.Distinct().Count() <= 1)
                    {
                        return false;
                    }
                    return values.Any(v => v != null);
                }).Select(s => new FloatMenuOption(s.ToStringTranslated(), delegate
                {
                    settings.SortBy = s;
                    BetterArchitectSettings.Save();
                    ClearSortCache();
                })).ToList();

                Find.WindowStack.Add(new FloatMenu(availableSortOptions));
            }
            if (Widgets.ButtonImage(toggleRect, settings.Ascending ? Assets.AscendingIcon : Assets.DescendingIcon))
            {
                settings.Ascending = !settings.Ascending;
                BetterArchitectSettings.Save();
                SoundDefOf.Tick_High.PlayOneShotOnCamera();
                ClearSortCache();
            }

            var buttonRect = new Rect(rect.x - 30f, rect.y + 4f, 24f, 24f).ExpandedBy(1f);
            var icon = isEditModeEnabled ? Assets.EditIconHighlighted : Assets.EditIcon;

            if (Widgets.ButtonImage(buttonRect, icon))
            {
                if (!isBlueprintCategory)
                {
                    BetterArchitectSettings.editMode = !BetterArchitectSettings.editMode;
                    BamDragDrop.Clear();
                    BetterArchitectSettings.Save();
                }
            }

            if (isEditModeEnabled)
            {
                Widgets.DrawHighlight(buttonRect);
            }

            TooltipHandler.TipRegion(buttonRect, "BA.EditModeToggleTooltip".Translate());
        }

        private static void SortDesignators(List<Designator> designators, SortSettings settings, DesignationCategoryDef category)
        {
            if (settings.SortBy == SortBy.Default) return;

            var cacheKey = new SortCacheKey(designators, settings, category);
            if (IsCacheValid(cacheKey, designators, settings))
            {
                designators.Clear();
                designators.AddRange(cachedSortedDesignators[cacheKey]);
                return;
            }
            PerformSortDesignators(designators, settings);
            UpdateCache(cacheKey, designators, settings);
        }

        private static bool IsCacheValid(SortCacheKey cacheKey, List<Designator> designators, SortSettings settings)
        {
            if (!cachedSortedDesignators.ContainsKey(cacheKey))
                return false;
            var cachedList = cachedSortedDesignators[cacheKey];
            if (cachedList.Count != designators.Count)
                return false;
            return true;
        }

        private static bool AreSortSettingsEqual(SortSettings a, SortSettings b)
        {
            if (a == null || b == null)
                return a == b;

            return a.SortBy == b.SortBy && a.Ascending == b.Ascending;
        }

        private static void UpdateCache(SortCacheKey cacheKey, List<Designator> designators, SortSettings settings)
        {
            cachedSortedDesignators[cacheKey] = new List<Designator>(designators);
        }

        private static void ClearSortCache()
        {
            cachedSortedDesignators.Clear();
        }

        private static void PerformSortDesignators(List<Designator> designators, SortSettings settings)
        {
            List<Designator> sortedDesignators;

            if (settings.SortBy == SortBy.Label)
            {
                sortedDesignators = designators.OrderBy(a => a.GetLabel()).ToList();
            }
            else
            {
                sortedDesignators = designators.OrderBy(a => GetSortValueFor(a, settings.SortBy).GetValueOrDefault(float.MinValue))
                                               .ThenBy(a => GetUiOrderFor(a))
                                               .ThenBy(a => a.GetLabel())
                                               .ToList();
            }
            if (!settings.Ascending)
            {
                sortedDesignators.Reverse();
            }
            designators.Clear();
            designators.AddRange(sortedDesignators);
        }

        private static float? GetSortValueFor(Designator d, SortBy sortBy)
        {
            BuildableDef buildable = GetBuildableDefFrom(d);
            if (buildable == null) return null;
            return sortBy switch
            {
                SortBy.Beauty => GetStatValueIfDefined(buildable, StatDefOf.Beauty, d),
                SortBy.Comfort => GetStatValueIfDefined(buildable, StatDefOf.Comfort, d),
                SortBy.Value => GetStatValueIfDefined(buildable, StatDefOf.MarketValue, d),
                SortBy.WorkToBuild => GetStatValueIfDefined(buildable, StatDefOf.WorkToBuild, d),
                SortBy.Health => GetStatValueIfDefined(buildable, StatDefOf.MaxHitPoints, d),
                SortBy.Cleanliness => GetStatValueIfDefined(buildable, StatDefOf.Cleanliness, d),
                SortBy.Flammability => GetStatValueIfDefined(buildable, StatDefOf.Flammability, d),
                SortBy.SkillRequired => buildable.constructionSkillPrerequisite,
                SortBy.CoverEffectiveness => buildable is ThingDef thingDef ? thingDef.fillPercent : (float?)null,
                SortBy.MaxPowerOutput => GetMaxPowerOutput(buildable),
                SortBy.PowerConsumption => GetPowerConsumption(buildable),
                SortBy.RecreationPower => GetStatValueIfDefined(buildable, StatDefOf.JoyGainFactor, d),
                SortBy.MoveSpeed => GetMoveSpeed(buildable),
                SortBy.TotalStorageCapacity => GetTotalStorageCapacity(buildable),
                SortBy.DoorOpeningSpeed => GetStatValueIfDefined(buildable, StatDefOf.DoorOpenSpeed, d),
                SortBy.WorkSpeedFactor => GetStatValueIfDefined(buildable, StatDefOf.WorkTableWorkSpeedFactor, d),
                _ => null
            };
        }

        private static ThingDef GetStuffFrom(BuildableDef buildable, Designator d = null)
        {
            if (buildable is not ThingDef thingDef || thingDef.MadeFromStuff is false) return null;

            if (d is Designator_Build db && db.StuffDefRaw != null)
            {
                return db.StuffDefRaw;
            }

            if (Find.CurrentMap == null) return null;

            foreach (ThingDef item in from stuff in Find.CurrentMap.resourceCounter.AllCountedAmounts.Keys
                                      orderby stuff.stuffProps?.commonality ?? float.PositiveInfinity descending, stuff.BaseMarketValue
                                      select stuff)
            {
                if (item.IsStuff && item.stuffProps.CanMake(thingDef) && (DebugSettings.godMode || Find.CurrentMap.listerThings.ThingsOfDef(item).Count > 0))
                {
                    return item;
                }
            }

            return null;
        }

        private static Designator DrawOrdersPanel(Rect rect, List<Designator> designators, DesignationCategoryDef category)
        {
            designators = VefHiddenDesignatorCache.FilterDesignatorsToList(designators);
            var gizmoSize = 75f;
            var gizmoSpacing = 5f;
            var rowHeight = gizmoSize + gizmoSpacing + 5f;
            var outRect = rect.ContractedBy(2f);
            outRect.width += 2;
            bool isEditModeEnabled = IsEditModeEnabledFor(category);

            if (isEditModeEnabled)
            {
                Bam_InlineDesignatorEditor.TryHandleOverlayInput(outRect, designators, ordersScrollPosition, true, category);
            }

            var columns = 2;
            var columnWidth = (outRect.width - 16f - (columns - 1) * gizmoSpacing) / columns;

            var rowCount = Mathf.CeilToInt((float)designators.Count / columns);
            var bottomUp = BetterArchitectSettings.fillBottomUp && !isEditModeEnabled;
            var viewRect = new Rect(0, 0, outRect.width - 16f, rowCount * rowHeight);
            outRect = AnchorToBottom(outRect, viewRect.height, bottomUp);

            Designator mouseoverGizmo = null;
            Designator interactedGizmo = null;
            Designator floatMenuGizmo = null;
            Event interactedEvent = null;
            HandleScrollBar(outRect, viewRect, ref ordersScrollPosition);
            Widgets.BeginScrollView(outRect, ref ordersScrollPosition, viewRect);
            GizmoGridDrawer.drawnHotKeys.Clear();
            
            for (var i = 0; i < designators.Count; i++)
            {
                int row = LayoutRow(i, columns, rowCount, bottomUp);
                int col = i % columns;
                var xPos = col * (gizmoSize + gizmoSpacing);
                var yPos = row * rowHeight;
                var designator = designators[i];
                var parms = new GizmoRenderParms
                {
                    highLight = ShouldHighLightGizmo(designator),
                    lowLight = ShouldLowLightGizmo(designator),
                    isFirst = i == 0,
                    multipleSelected = false
                };

                if (MysteryUnlockRuntime.Active && MysteryUnlockRuntime.DrawInsteadOfGizmo(new Vector2(xPos, yPos), gizmoSize, designator, parms))
                {
                    continue;
                }

                var result = designator.GizmoOnGUI(new Vector2(xPos, yPos), gizmoSize, parms);
                ProcessGizmoResult(result, designator, ref mouseoverGizmo, ref interactedGizmo, ref floatMenuGizmo, ref interactedEvent);
            }
            if (BetterArchitectSettings.debugShowUiOrder)
            {
                DebugUiOrderOverlay.DrawBadges(designators, Vector2.zero, columns, gizmoSize, gizmoSpacing, rowHeight, rowCount, bottomUp);
            }
            ProcessGizmoInteractions(interactedGizmo, floatMenuGizmo, interactedEvent);
            
            Widgets.EndScrollView();

            if (isEditModeEnabled)
            {
                Bam_InlineDesignatorEditor.DrawGridOverlay(outRect, designators, ordersScrollPosition, true, category);
            }

            return mouseoverGizmo;
        }

        private static void DoInfoBox(Designator designator)
        {
            Rect infoBoxRect = ArchitectCategoryTab.InfoRect;
            infoBoxRect.x += ExtensionMethods.LeftUIEdge;
            Find.WindowStack.ImmediateWindow(32520, infoBoxRect, WindowLayer.GameUI, delegate
            {
                if (designator == null) return;
                Rect rect = infoBoxRect.AtZero().ContractedBy(7f);
                Widgets.BeginGroup(rect);
                Rect titleRect = new Rect(0f, 0f, rect.width - designator.PanelReadoutTitleExtraRightMargin, 999f);
                Text.Font = GameFont.Small;
                Widgets.Label(titleRect, designator.LabelCap);
                float curY = Mathf.Max(24f, Text.CalcHeight(designator.LabelCap, titleRect.width));
                designator.DrawPanelReadout(ref curY, rect.width);
                Rect descRect = new Rect(0f, curY, rect.width, rect.height - curY);
                string desc = designator.Desc;
                GenText.SetTextSizeToFit(desc, descRect);
                desc = desc.TruncateHeight(descRect.width, descRect.height);
                Widgets.Label(descRect, desc);
                Widgets.EndGroup();
            });
        }

        private static float GetUiOrderFor(Designator d)
        {
            BuildableDef buildable = GetBuildableDefFrom(d);
            return buildable?.uiOrder ?? float.MaxValue;
        }

        private static BuildableDef GetBuildableDefFrom(Designator d)
        {
            if (d is Designator_Build db) return db.PlacingDef;
            if (d is Designator_Dropdown dd) return dd.Elements.OfType<Designator_Build>().FirstOrDefault()?.PlacingDef;
            return null;
        }

        private static TechLevel GetTechLevelFor(Designator d)
        {
            var b = GetBuildableDefFrom(d);
            if (b?.researchPrerequisites != null && b.researchPrerequisites.Any(x => x.techLevel != TechLevel.Undefined))
            {
                var highestTechLevel = b.researchPrerequisites
                    .Where(x => x.techLevel != TechLevel.Undefined)
                    .Max(x => x.techLevel);
                return highestTechLevel;
            }
            var techLevel = (b as ThingDef)?.techLevel;
            return (techLevel == TechLevel.Undefined || techLevel == null) ? TechLevel.Neolithic : techLevel.Value;
        }

        private static Color GetColorFor(TechLevel l)
        {
            return l switch
            {
                TechLevel.Spacer => new Color(0.6f, 0.9f, 1f),
                TechLevel.Ultra => new Color(0.9f, 0.7f, 1f),
                TechLevel.Industrial => new Color(0.7f, 1f, 0.7f),
                TechLevel.Medieval => new Color(1f, 0.9f, 0.6f),
                TechLevel.Neolithic => new Color(1f, 0.7f, 0.7f),
                TechLevel.Archotech => Color.yellow,
                _ => Color.gray
            };
        }

        private static void PopulateMaterials(Dictionary<MaterialInfo, List<Designator>> floorsByMaterial, MaterialInfo freeKey, Designator element)
        {
            var costs = GetFloorCosts(element);
            if (costs.NullOrEmpty())
            {
                AddFloor(element, freeKey, floorsByMaterial);
            }
            else
            {
                foreach (var cost in costs)
                {
                    if (DebugSettings.godMode || Find.CurrentMap.listerThings.ThingsOfDef(cost.thingDef).Any())
                    {
                        AddFloor(element, new MaterialInfo(cost.thingDef.LabelCap, cost.thingDef.uiIcon, cost.thingDef.uiIconColor, cost.thingDef), floorsByMaterial);
                    }
                }
            }
        }

        private static void AddFloor(Designator designator, MaterialInfo key, Dictionary<MaterialInfo, List<Designator>> floorsByMaterial)
        {
            if (!floorsByMaterial.ContainsKey(key)) floorsByMaterial[key] = new List<Designator>();
            if (!floorsByMaterial[key].Contains(designator)) floorsByMaterial[key].Add(designator);
        }
        private static void HandleScrollBar(Rect outRect, Rect viewRect, ref Vector2 scrollPosition)
        {
            if (Event.current.type == EventType.ScrollWheel && Mouse.IsOver(outRect))
            {
                scrollPosition.y += Event.current.delta.y * 20f;
                float num = 0f;
                float num2 = viewRect.height - outRect.height;
                if (scrollPosition.y < num)
                {
                    scrollPosition.y = num;
                }
                if (scrollPosition.y > num2)
                {
                    scrollPosition.y = num2;
                }
                Event.current.Use();
            }
        }

        private static void DrawOptionBackground(Rect rect, bool selected, bool highlight = false, bool lowlight = false)
        {
            if (selected)
            {
                DrawOptionSelected(rect);
            }
            else
            {
                DrawOptionUnselected(rect, highlight, lowlight);
            }
            Widgets.DrawHighlightIfMouseover(rect);
        }

        public static void DrawOptionSelected(Rect rect)
        {
            GUI.color = Widgets.OptionSelectedBGFillColor;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = Widgets.OptionSelectedBGBorderColor;
            Widgets.DrawBox(rect, 1);
            GUI.color = Color.white;
        }

        public static void DrawOptionUnselected(Rect rect, bool highlight = false, bool lowlight = false)
        {
            if (lowlight)
            {
                GUI.color = CategoryLowlightColor;
            }
            else
            {
                GUI.color = Widgets.OptionUnselectedBGFillColor;
            }
            GUI.DrawTexture(rect, Texture2D.whiteTexture);

            if (!highlight && !lowlight)
            {
                GUI.color = Widgets.OptionUnselectedBGBorderColor;
                Widgets.DrawBox(rect, 1);
            }
            else if (highlight)
            {
                GUI.color = CategoryHighlightColor;
                Widgets.DrawBox(rect, 1);
            }
            GUI.color = Color.white;
        }


        private static bool MatchesSearch(Designator designator)
        {
            if (currentArchitectCategoryTab?.quickSearchFilter?.Active != true)
                return true;

            return currentArchitectCategoryTab.quickSearchFilter.Matches(designator.LabelCap);
        }

        private static bool ShouldLowLightGizmo(Designator designator)
        {
            if (currentArchitectCategoryTab?.quickSearchFilter?.Active != true)
                return false;

            return !MatchesSearch(designator);
        }

        private static bool ShouldHighLightGizmo(Designator designator)
        {
            if (currentArchitectCategoryTab?.quickSearchFilter?.Active != true)
                return false;

            return MatchesSearch(designator);
        }

        private static List<ThingDefCountClass> GetFloorCosts(Designator designator)
        {
            var costs = new List<ThingDefCountClass>();
            BuildableDef floor = GetBuildableDefFrom(designator);
            if (floor?.costList != null) costs.AddRange(floor.costList);
            if (floor?.costStuffCount > 0 && floor.stuffCategories != null)
            {
                var allStuff = DefDatabase<ThingDef>.AllDefs
                    .Where(y => y.stuffProps?.categories != null && y.stuffProps.categories.Any(cat => floor.stuffCategories.Contains(cat)));
                foreach (var item in allStuff)
                {
                    costs.Add(new ThingDefCountClass(item, floor.costStuffCount));
                }
            }
            return costs;
        }

        private static float? GetMaxPowerOutput(BuildableDef buildable)
        {
            if (buildable is ThingDef thingDef)
            {
                var powerComp = thingDef.GetCompProperties<CompProperties_Power>();
                if (powerComp != null)
                {
                    if (powerComp.basePowerConsumption < 0)
                    {
                        return -powerComp.basePowerConsumption;
                    }
                }
            }
            return null;
        }

        private static float? GetPowerConsumption(BuildableDef buildable)
        {
            if (buildable is ThingDef thingDef)
            {
                var powerComp = thingDef.GetCompProperties<CompProperties_Power>();
                if (powerComp != null)
                {
                    if (powerComp.basePowerConsumption > 0)
                    {
                        return powerComp.basePowerConsumption;
                    }
                }
            }
            return null;
        }

        private static float? GetStatValueIfDefined(BuildableDef buildable, StatDef statDef, Designator d = null)
        {
            if (statDef.showIfUndefined is false && buildable.StatBaseDefined(statDef) is false)
            {
                return null;
            }
            var stuff = GetStuffFrom(buildable, d);
            var value = buildable.GetStatValueAbstract(statDef, stuff);
            return value;
        }

        private static float? GetTotalStorageCapacity(BuildableDef buildable)
        {
            if (buildable is ThingDef thingDef && typeof(Building_Storage).IsAssignableFrom(thingDef.thingClass) && thingDef.building != null && thingDef.building.maxItemsInCell > 0)
            {
                return thingDef.building.maxItemsInCell * thingDef.size.x * thingDef.size.z;
            }
            return null;
        }

        private static string GetLabel(this Designator designator)
        {
            if (designator is Designator_Build buildDesignator)
            {
                var oldWriteStuff = buildDesignator.writeStuff;
                buildDesignator.writeStuff = false;
                var label = buildDesignator.LabelCap;
                buildDesignator.writeStuff = oldWriteStuff;
                return label;
            }
            return designator.LabelCap;
        }
        
        private static void ProcessGizmoResult(GizmoResult result, Designator designator, ref Designator mouseoverGizmo, ref Designator interactedGizmo, ref Designator floatMenuGizmo, ref Event interactedEvent)
        {
            if (result.State >= GizmoState.Mouseover) mouseoverGizmo = designator;
            if (result.State == GizmoState.Interacted)
            {
                interactedGizmo = designator;
                interactedEvent = result.InteractEvent;
            }
            else if (result.State == GizmoState.OpenedFloatMenu)
            {
                floatMenuGizmo = designator;
                interactedEvent = result.InteractEvent;
            }
        }
        
        private static void ProcessGizmoInteractions(Designator interactedGizmo, Designator floatMenuGizmo, Event interactedEvent)
        {
            if (interactedGizmo != null)
            {
                if (DubsMintMenusActive)
                {
                    InitializeDubsMintMenusReflection();
                }
                if (DubsMintMenusActive && IsDubsMintMenusEditMode())
                {
                    ToggleDesignatorInWheel(interactedGizmo);
                    Event.current.Use();
                }
                else
                {
                    interactedGizmo.ProcessInput(interactedEvent);
                    Event.current.Use();
                }
            }
            if (floatMenuGizmo != null)
            {
                var floatMenuOptions = floatMenuGizmo.RightClickFloatMenuOptions.ToList();
                if (floatMenuOptions.Any())
                {
                    Find.WindowStack.Add(new FloatMenu(floatMenuOptions));
                    Event.current.Use();
                }
                else
                {
                    floatMenuGizmo.ProcessInput(interactedEvent);
                    Event.current.Use();
                }
            }
        }
        
        private static float GetCategoryViewHeight(int itemCount)
        {
            return itemCount * 41f;
        }

        private static System.Type mainTabWindowMayaMenuType;
        private static System.Reflection.FieldInfo editModeField;
        private static System.Reflection.MethodInfo mintWheelAssignMethod;
        private static System.Reflection.MethodInfo refreshDesignatorCachesMethod;
        private static bool? _dubsMintMenusActive;
        public static bool DubsMintMenusActive => _dubsMintMenusActive ??= ModsConfig.IsActive("Dubwise.DubsMintMenus");

        private static void InitializeDubsMintMenusReflection()
        {
            if (mainTabWindowMayaMenuType != null)
                return;

            if (!DubsMintMenusActive)
                return;

            try
            {
                mainTabWindowMayaMenuType = AccessTools.TypeByName("DubsMintMenus.MainTabWindow_MayaMenu");
                if (mainTabWindowMayaMenuType == null)
                {
                    Log.Error("InitializeDubsMintMenusReflection: mainTabWindowMayaMenuType is null");
                    return;
                }
                editModeField = AccessTools.Field(mainTabWindowMayaMenuType, "EditMode");
                if (editModeField == null)
                {
                    Log.Error("InitializeDubsMintMenusReflection: editModeField is null");
                    return;
                }
                refreshDesignatorCachesMethod = AccessTools.Method(mainTabWindowMayaMenuType, "RefreshDesignatorCaches");
                if (refreshDesignatorCachesMethod == null)
                {
                    Log.Error("InitializeDubsMintMenusReflection: refreshDesignatorCachesMethod is null");
                    return;
                }

                var mintWheelType = AccessTools.TypeByName("DubsMintMenus.MintWheel");
                if (mintWheelType == null)
                {
                    Log.Error("InitializeDubsMintMenusReflection: mintWheelType is null");
                    return;
                }
                mintWheelAssignMethod = AccessTools.Method(mintWheelType, "Assign");
                if (mintWheelAssignMethod == null)
                {
                    Log.Error("InitializeDubsMintMenusReflection: mintWheelAssignMethod is null");
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Error in InitializeDubsMintMenusReflection: {ex}");
            }
        }

        private static bool IsDubsMintMenusEditMode()
        {
            try
            {
                return (bool)editModeField.GetValue(null);
            }
            catch
            {
                return false;
            }
        }

        private static void ToggleDesignatorInWheel(Designator designator)
        {
            try
            {
                mintWheelAssignMethod.Invoke(null, new object[] { designator });
                refreshDesignatorCachesMethod.Invoke(null, null);
            }
            catch (Exception ex)
            {
                Log.Warning($"BetterArchitect: Failed to toggle designator in wheel: {ex}");
            }
        }

        private static System.Type vehicleBuildDefType;
        private static System.Reflection.FieldInfo thingToSpawnProp;
        private static System.Reflection.FieldInfo vehicleStatsField;
        private static System.Reflection.FieldInfo statDefProp;
        private static System.Reflection.PropertyInfo workerProp;
        private static System.Reflection.MethodInfo getValueMethod;

        private static void InitializeVehicleFrameworkReflection()
        {
            if (vehicleBuildDefType != null) return;

            try
            {
                vehicleBuildDefType = AccessTools.TypeByName("Vehicles.VehicleBuildDef");
                if (vehicleBuildDefType == null)
                {
                    Log.Error("InitializeVehicleFrameworkReflection: vehicleBuildDefType is null");
                    return;
                }
                thingToSpawnProp = AccessTools.Field(vehicleBuildDefType, "thingToSpawn");
                if (thingToSpawnProp == null)
                {
                    Log.Error("InitializeVehicleFrameworkReflection: thingToSpawnProp is null");
                    return;
                }
                var vehicleDefType = AccessTools.TypeByName("Vehicles.VehicleDef");
                if (vehicleDefType != null)
                {
                    vehicleStatsField = AccessTools.Field(vehicleDefType, "vehicleStats");
                    if (vehicleStatsField == null)
                    {
                        Log.Error("InitializeVehicleFrameworkReflection: vehicleStatsField is null");
                        return;
                    }
                }
                else
                {
                    Log.Error("InitializeVehicleFrameworkReflection: vehicleDefType is null");
                    return;
                }
                var vehicleStatModifierType = AccessTools.TypeByName("Vehicles.VehicleStatModifier");
                if (vehicleStatModifierType != null)
                {
                    statDefProp = AccessTools.Field(vehicleStatModifierType, "statDef");
                    if (statDefProp == null)
                    {
                        Log.Error("InitializeVehicleFrameworkReflection: statDefProp is null");
                        return;
                    }
                }
                else
                {
                    Log.Error("InitializeVehicleFrameworkReflection: vehicleStatModifierType is null");
                    return;
                }
                var vehicleStatDefType = AccessTools.TypeByName("Vehicles.VehicleStatDef");
                if (vehicleStatDefType != null)
                {
                    workerProp = AccessTools.Property(vehicleStatDefType, "Worker");
                    if (workerProp == null)
                    {
                        Log.Error("InitializeVehicleFrameworkReflection: workerProp is null");
                        return;
                    }
                }
                else
                {
                    Log.Error("InitializeVehicleFrameworkReflection: vehicleStatDefType is null");
                    return;
                }
                var vehicleStatWorkerType = AccessTools.TypeByName("Vehicles.VehicleStatWorker");
                if (vehicleStatWorkerType != null)
                {
                    getValueMethod = AccessTools.Method(vehicleStatWorkerType, "GetValueAbstract", new[] { vehicleDefType });
                    if (getValueMethod == null)
                    {
                        Log.Error("InitializeVehicleFrameworkReflection: getValueMethod is null");
                        return;
                    }
                }
                else
                {
                    Log.Error("InitializeVehicleFrameworkReflection: vehicleStatWorkerType is null");
                    return;
                }
            }
            catch (System.Exception ex)
            {
                Log.Error($"Error in InitializeVehicleFrameworkReflection: {ex}");
            }
        }

        private static bool? _vehicleFrameworkActive;
        public static bool VehicleFrameworkActive => _vehicleFrameworkActive ??= ModsConfig.IsActive("SmashPhil.VehicleFramework");
        private static float? GetMoveSpeed(BuildableDef buildable)
        {
            if (VehicleFrameworkActive)
            {
                InitializeVehicleFrameworkReflection();
                if (vehicleBuildDefType.IsAssignableFrom(buildable.GetType()) is false) return null;
                try
                {
                    var vehicleDef = thingToSpawnProp.GetValue(buildable);
                    if (vehicleDef == null)
                    {
                        Log.Error("GetMoveSpeed: vehicleDef is null");
                        return null;
                    }

                    var vehicleStats = vehicleStatsField.GetValue(vehicleDef) as System.Collections.IList;

                    foreach (var statModifier in vehicleStats)
                    {
                        var statDef = statDefProp.GetValue(statModifier) as Def;
                        if (statDef.defName == "MoveSpeed")
                        {
                            var worker = workerProp.GetValue(statDef);
                            if (worker == null)
                            {
                                Log.Error("GetMoveSpeed: worker is null");
                                return null;
                            }

                            var result = getValueMethod.Invoke(worker, new object[] { vehicleDef });
                            if (result is float f)
                            {
                                return f;
                            }
                            else
                            {
                                Log.Error("GetMoveSpeed: result is not a float");
                                return null;
                            }
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    Log.Error($"Error in GetMoveSpeed for VehicleFramework: {ex}");
                }
            }

            return null;
        }
    }
}

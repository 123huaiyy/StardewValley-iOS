using System;
using System.Collections;
using System.Collections.Generic;
using SVMono.GameFixes;

namespace SVMono.Tests;

internal static class SmartMenuTapTests
{
    public static void Run(Action<bool, string> assert)
    {
        var chestItems = new object?[36];
        chestItems[0] = new MockItem("Wood", 50);

        var playerBag = new MockEnumerableOnlyInventory(new object?[] { new MockItem("Stone", 10), null });

        var occupiedChestSlot = new PrimaryMocks.ClickableComponent("0", 100, 100, 64, 64);
        var emptyChestSlot = new PrimaryMocks.ClickableComponent("1", 170, 100, 64, 64);
        var occupiedBagSlot = new FallbackMocks.ClickableComponent("0", 100, 300, 64, 64);
        var emptyBagSlot = new FallbackMocks.ClickableComponent("1", 170, 300, 64, 64);

        var chestInvMenu = new PrimaryMocks.InventoryMenu(
            new List<PrimaryMocks.ClickableComponent> { occupiedChestSlot, emptyChestSlot },
            chestItems);
        var bagInvMenu = new FallbackMocks.InventoryMenu(
            new List<FallbackMocks.ClickableComponent> { occupiedBagSlot, emptyBagSlot },
            playerBag);

        var titleMenu = new TitleMenu();
        var grabMenu = new ItemGrabMenu(chestInvMenu, bagInvMenu, new PrimaryMocks.ClickableComponent("close", 900, 50, 48, 48));
        var craftingRecipeBtn = new PrimaryMocks.ClickableComponent("recipe_chest", 120, 120, 64, 64);
        var craftingPage = new CraftingPage(bagInvMenu, craftingRecipeBtn, new PrimaryMocks.ClickableComponent("close", 900, 50, 48, 48));
        var invPage = new InventoryPage(bagInvMenu, new PrimaryMocks.ClickableComponent("close", 900, 50, 48, 48));
        var mapPage = new MapPage();

        var gameMenu = new GameMenu(
            new List<object> { invPage, mapPage, craftingPage },
            new List<PrimaryMocks.ClickableComponent>
            {
                new("invTab", 100, 20, 64, 64),
                new("mapTab", 170, 20, 64, 64),
                new("craftTab", 240, 20, 64, 64),
            },
            new PrimaryMocks.ClickableComponent("gmClose", 920, 20, 48, 48));

        // 1. ResolveEffectiveMenu + IsItemStackMenu
        assert(!MobileTouchController.IsItemStackMenu(null, 3), "IsItemStackMenu returns false when activeMenu is null");
        assert(!MobileTouchController.IsItemStackMenu(grabMenu, 0), "IsItemStackMenu returns false outside playingGameMode (mode != 3)");
        assert(!MobileTouchController.IsItemStackMenu(titleMenu, 3), "IsItemStackMenu returns false for TitleMenu");
        assert(MobileTouchController.IsItemStackMenu(grabMenu, 3), "IsItemStackMenu returns true for ItemGrabMenu");
        assert(MobileTouchController.IsItemStackMenu(new CustomAnvilMenu(), 3), "IsItemStackMenu detects MenuWithInventory subclasses");

        var parentWithChild = new TitleMenu { ChildMenu = grabMenu };
        var cyclicChild = new TitleMenu();
        cyclicChild.ChildMenu = cyclicChild;
        assert(ReferenceEquals(MobileTouchController.ResolveEffectiveMenu(parentWithChild), grabMenu),
            "ResolveEffectiveMenu unwraps GetChildMenu() chains");
        assert(ReferenceEquals(MobileTouchController.ResolveEffectiveMenu(cyclicChild), cyclicChild),
            "ResolveEffectiveMenu stops safely on self-referential GetChildMenu()");
        assert(MobileTouchController.IsItemStackMenu(parentWithChild, 3),
            "IsItemStackMenu unwraps child ItemGrabMenu hosted on another menu");

        gameMenu.currentTab = 0; // InventoryPage
        assert(MobileTouchController.IsItemStackMenu(gameMenu, 3), "IsItemStackMenu returns true on GameMenu InventoryPage tab");
        gameMenu.currentTab = 1; // MapPage
        assert(!MobileTouchController.IsItemStackMenu(gameMenu, 3), "IsItemStackMenu returns false on GameMenu MapPage tab");
        gameMenu.currentTab = 2; // CraftingPage
        assert(MobileTouchController.IsItemStackMenu(gameMenu, 3), "IsItemStackMenu returns true on GameMenu CraftingPage tab");

        // 2. GameMenu + InventoryPage routing (FallbackMocks.InventoryMenu + IEnumerable-only Inventory)
        gameMenu.currentTab = 0;
        assert(!MobileTouchController.ShouldSmartSingleTapUseLeftClick(gameMenu, 110, 310),
            "GameMenu InventoryPage: occupied bag slot stays Right-Click for single-item pick");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(gameMenu, 180, 310),
            "GameMenu InventoryPage: empty bag slot routes to Left-Click for dropping held item");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(gameMenu, 250, 30),
            "GameMenu: tapping tab bar routes to Left-Click");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(gameMenu, 930, 30),
            "GameMenu: tapping close button routes to Left-Click");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(gameMenu, 600, 400),
            "GameMenu InventoryPage: tapping organize/trash area routes to Left-Click");

        // 3. ItemGrabMenu routing (PrimaryMocks.InventoryMenu + FallbackMocks.InventoryMenu + child-menu unwrap)
        assert(!MobileTouchController.ShouldSmartSingleTapUseLeftClick(grabMenu, 110, 110),
            "ItemGrabMenu: occupied chest slot stays Right-Click");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(grabMenu, 180, 110),
            "ItemGrabMenu: empty chest slot routes to Left-Click");
        assert(!MobileTouchController.ShouldSmartSingleTapUseLeftClick(parentWithChild, 110, 310),
            "Child ItemGrabMenu: occupied bag slot via IEnumerable-only Inventory stays Right-Click");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(parentWithChild, 180, 310),
            "Child ItemGrabMenu: empty bag slot routes to Left-Click");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(grabMenu, 500, 110),
            "ItemGrabMenu: organize/fill-stacks/empty margin routes to Left-Click");

        // 4. CraftingPage routing (both directly and inside GameMenu)
        gameMenu.currentTab = 2;
        assert(!MobileTouchController.ShouldSmartSingleTapUseLeftClick(gameMenu, 130, 130),
            "GameMenu CraftingPage: recipe slot stays Right-Click");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(craftingPage, 500, 200),
            "CraftingPage: scroll arrow/empty margin routes to Left-Click");
        assert(!MobileTouchController.ShouldSmartSingleTapUseLeftClick(craftingPage, 110, 310),
            "CraftingPage: occupied bag slot stays Right-Click");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(craftingPage, 180, 310),
            "CraftingPage: empty bag slot routes to Left-Click");

        // 5. ShopMenu routing
        var shopMenu = new ShopMenu(
            bagInvMenu,
            new List<object?> { new MockItem("Seeds", 1), null },
            new List<PrimaryMocks.ClickableComponent>
            {
                new("sale0", 200, 100, 400, 60),
                new("sale1", 200, 170, 400, 60),
            },
            new PrimaryMocks.ClickableComponent("shopClose", 900, 50, 48, 48));
        assert(!MobileTouchController.ShouldSmartSingleTapUseLeftClick(shopMenu, 250, 120),
            "ShopMenu: occupied forSale item row stays Right-Click (buy 1)");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(shopMenu, 250, 190),
            "ShopMenu: null/empty forSale row routes to Left-Click");
        assert(!MobileTouchController.ShouldSmartSingleTapUseLeftClick(shopMenu, 110, 310),
            "ShopMenu: occupied player bag slot stays Right-Click (sell 1)");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(shopMenu, 180, 310),
            "ShopMenu: empty player bag slot routes to Left-Click");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(shopMenu, 800, 200),
            "ShopMenu: scrollbar / outside slots routes to Left-Click");
        shopMenu.currentItemIndex = 1;
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(shopMenu, 250, 120),
            "ShopMenu scrolled: row pointing to null forSale slot routes to Left-Click");

        // 6. Mod item menu with custom item grid + bottom InventoryMenu
        var modMenu = new ItemSpawnerMenu(bagInvMenu, new PrimaryMocks.ClickableComponent("modClose", 900, 50, 48, 48));
        assert(MobileTouchController.IsItemStackMenu(modMenu, 3),
            "IsItemStackMenu detects mod ItemSpawnerMenu");
        assert(!MobileTouchController.ShouldSmartSingleTapUseLeftClick(modMenu, 450, 120),
            "Mod ItemSpawnerMenu: custom mod item grid stays Right-Click");
        assert(!MobileTouchController.ShouldSmartSingleTapUseLeftClick(modMenu, 110, 310),
            "Mod ItemSpawnerMenu: occupied InventoryMenu slot stays Right-Click");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(modMenu, 180, 310),
            "Mod ItemSpawnerMenu: empty InventoryMenu slot routes to Left-Click");
        assert(MobileTouchController.ShouldSmartSingleTapUseLeftClick(modMenu, 910, 60),
            "Mod ItemSpawnerMenu: upperRightCloseButton routes to Left-Click");
    }

    private sealed class MockItem
    {
        public readonly string Name;
        public readonly int Stack;
        public MockItem(string name, int stack) { Name = name; Stack = stack; }
    }

    private sealed class MockEnumerableOnlyInventory : IEnumerable
    {
        private readonly object?[] items;
        public MockEnumerableOnlyInventory(object?[] items) => this.items = items;
        public IEnumerator GetEnumerator() => items.GetEnumerator();
    }

    private static class PrimaryMocks
    {
        public sealed class ClickableComponent
        {
            public string name;
            private readonly int x, y, w, h;
            public ClickableComponent(string name, int x, int y, int w, int h)
            {
                this.name = name;
                this.x = x;
                this.y = y;
                this.w = w;
                this.h = h;
            }
            public bool containsPoint(int px, int py) => px >= x && px < x + w && py >= y && py < y + h;
        }

        public sealed class InventoryMenu
        {
            public List<ClickableComponent> inventory;
            public object?[] actualInventory;
            public InventoryMenu(List<ClickableComponent> inventory, object?[] actualInventory)
            {
                this.inventory = inventory;
                this.actualInventory = actualInventory;
            }
            public int getInventoryPositionOfClick(int x, int y)
            {
                for (int i = 0; i < inventory.Count; i++)
                {
                    if (inventory[i].containsPoint(x, y))
                        return i;
                }
                return -1;
            }
            public object? getItemAt(int x, int y)
            {
                int idx = getInventoryPositionOfClick(x, y);
                return idx >= 0 && idx < actualInventory.Length ? actualInventory[idx] : null;
            }
        }
    }

    private static class FallbackMocks
    {
        public sealed class ClickableComponent
        {
            public string name;
            private readonly int x, y, w, h;
            public ClickableComponent(string name, int x, int y, int w, int h)
            {
                this.name = name;
                this.x = x;
                this.y = y;
                this.w = w;
                this.h = h;
            }
            public bool containsPoint(int px, int py) => px >= x && px < x + w && py >= y && py < y + h;
        }

        public sealed class InventoryMenu
        {
            public List<ClickableComponent> inventory;
            public object actualInventory;
            public InventoryMenu(List<ClickableComponent> inventory, object actualInventory)
            {
                this.inventory = inventory;
                this.actualInventory = actualInventory;
            }
        }
    }

    private sealed class TitleMenu
    {
        public object? ChildMenu;
        public object? GetChildMenu() => ChildMenu;
    }

    private class MenuWithInventory
    {
        public PrimaryMocks.ClickableComponent? upperRightCloseButton;
    }

    private sealed class CustomAnvilMenu : MenuWithInventory { }

    private sealed class MapPage { }

    private sealed class InventoryPage
    {
        public FallbackMocks.InventoryMenu inventory;
        public PrimaryMocks.ClickableComponent upperRightCloseButton;
        public InventoryPage(FallbackMocks.InventoryMenu inventory, PrimaryMocks.ClickableComponent closeBtn)
        {
            this.inventory = inventory;
            upperRightCloseButton = closeBtn;
        }
    }

    private sealed class CraftingPage
    {
        public FallbackMocks.InventoryMenu inventory;
        public PrimaryMocks.ClickableComponent upperRightCloseButton;
        public List<Dictionary<PrimaryMocks.ClickableComponent, object>> pagesOfCraftingRecipes;
        public int currentCraftingPage = 0;
        public CraftingPage(
            FallbackMocks.InventoryMenu inventory,
            PrimaryMocks.ClickableComponent recipeBtn,
            PrimaryMocks.ClickableComponent closeBtn)
        {
            this.inventory = inventory;
            upperRightCloseButton = closeBtn;
            pagesOfCraftingRecipes = new List<Dictionary<PrimaryMocks.ClickableComponent, object>>
            {
                new() { [recipeBtn] = new object() }
            };
        }
    }

    private sealed class ItemGrabMenu : MenuWithInventory
    {
        public PrimaryMocks.InventoryMenu ItemsToGrabMenu;
        public FallbackMocks.InventoryMenu inventory;
        public ItemGrabMenu(
            PrimaryMocks.InventoryMenu chestMenu,
            FallbackMocks.InventoryMenu bagMenu,
            PrimaryMocks.ClickableComponent closeBtn)
        {
            ItemsToGrabMenu = chestMenu;
            inventory = bagMenu;
            upperRightCloseButton = closeBtn;
        }
    }

    private sealed class ShopMenu
    {
        public FallbackMocks.InventoryMenu inventory;
        public List<object?> forSale;
        public List<PrimaryMocks.ClickableComponent> forSaleButtons;
        public int currentItemIndex = 0;
        public PrimaryMocks.ClickableComponent upperRightCloseButton;
        public ShopMenu(
            FallbackMocks.InventoryMenu inventory,
            List<object?> forSale,
            List<PrimaryMocks.ClickableComponent> forSaleButtons,
            PrimaryMocks.ClickableComponent closeBtn)
        {
            this.inventory = inventory;
            this.forSale = forSale;
            this.forSaleButtons = forSaleButtons;
            upperRightCloseButton = closeBtn;
        }
    }

    private sealed class ItemSpawnerMenu
    {
        public FallbackMocks.InventoryMenu inventory;
        public PrimaryMocks.ClickableComponent upperRightCloseButton;
        public ItemSpawnerMenu(FallbackMocks.InventoryMenu inventory, PrimaryMocks.ClickableComponent closeBtn)
        {
            this.inventory = inventory;
            upperRightCloseButton = closeBtn;
        }
    }

    private sealed class GameMenu
    {
        public int currentTab;
        public List<object> pages;
        public List<PrimaryMocks.ClickableComponent> tabs;
        public PrimaryMocks.ClickableComponent upperRightCloseButton;
        public GameMenu(
            List<object> pages,
            List<PrimaryMocks.ClickableComponent> tabs,
            PrimaryMocks.ClickableComponent closeBtn)
        {
            this.pages = pages;
            this.tabs = tabs;
            upperRightCloseButton = closeBtn;
        }
    }
}

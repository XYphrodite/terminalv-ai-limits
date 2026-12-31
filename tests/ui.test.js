import assert from "node:assert/strict";
import test from "node:test";
import {
  SERVICE_GROUPS,
  activate,
  formatRemainingPercent,
  groupServices,
  isServiceExhausted,
  remainingPercent,
  serviceGroupId,
  servicePriority,
  serviceTone,
  sortServices
} from "../ui/main.js";

test("ai-limits orders exhausted Grok above stale Kimi across the 5 canonical groups", () => {
  const future = new Date(Date.now() + 3600_000).toISOString();
  const input = [
    { id: "claude", name: "Claude", installed: true, authenticated: true, authOk: false, limits: [] },
    { id: "codex", name: "Codex", installed: true, authenticated: true, authOk: false, limits: [] },
    { id: "grok", name: "Grok", installed: true, authenticated: true, authOk: true, limits: [{ id: "w", title: "7 дней", usedPercent: 100, resetsAt: future }] },
    { id: "agy", name: "agy", installed: true, authenticated: true, authOk: true, limits: [{ id: "5h", title: "5 часов", usedPercent: 57, resetsAt: future }] },
    { id: "mimo", name: "MiMo", installed: true, authenticated: false, authOk: false, limits: [] },
    { id: "kimi", name: "Kimi", installed: true, authenticated: true, authOk: true, limitsStale: true, limits: [] },
    { id: "muse", name: "Muse", installed: true, authenticated: true, authOk: true, limits: [] },
    { id: "missing-cli", name: "Missing", installed: false, authenticated: false, authOk: false, limits: [] }
  ];

  const sorted = sortServices(input);
  assert.deepEqual(
    sorted.map(s => s.id),
    ["agy", "muse", "grok", "kimi", "claude", "codex", "mimo", "missing-cli"]
  );

  assert.equal(servicePriority(input[3]), 0, "usable quota (<100%) is priority 0");
  assert.equal(servicePriority(input[6]), 1, "active without quota bars is priority 1");
  assert.equal(servicePriority(input[2]), 2, "exhausted (100%) is priority 2 (above stale)");
  assert.equal(servicePriority(input[5]), 3, "stale cache is priority 3 (below exhausted)");
  assert.equal(servicePriority(input[0]), 4, "expired auth is priority 4");
  assert.equal(servicePriority(input[4]), 5, "unauthenticated is priority 5");
  assert.equal(servicePriority(input[7]), 6, "not installed is priority 6");

  assert.equal(serviceGroupId(input[3]), "available");
  assert.equal(serviceGroupId(input[6]), "available");
  assert.equal(serviceGroupId(input[2]), "exhausted");
  assert.equal(serviceGroupId(input[5]), "stale");
  assert.equal(serviceGroupId(input[0]), "unauth");
  assert.equal(serviceGroupId(input[4]), "unauth");
  assert.equal(serviceGroupId(input[7]), "missing");

  const groups = groupServices(input);
  assert.deepEqual(
    groups.map(g => ({ id: g.id, title: g.title, ids: g.services.map(s => s.id) })),
    [
      { id: "available", title: "Лимиты есть", ids: ["agy", "muse"] },
      { id: "exhausted", title: "Лимитов нет", ids: ["grok"] },
      { id: "stale", title: "Кэш устарел", ids: ["kimi"] },
      { id: "unauth", title: "Нет авторизации", ids: ["claude", "codex", "mimo"] },
      { id: "missing", title: "Не установлено", ids: ["missing-cli"] }
    ]
  );

  assert.deepEqual(
    SERVICE_GROUPS.map(g => g.title),
    ["Лимиты есть", "Лимитов нет", "Кэш устарел", "Нет авторизации", "Не установлено"]
  );
});

test("ai-limits renders collapsible groups, preserves collapsed state, and keeps non-expired stale limits visible", async () => {
  function makeNode(tag) {
    const classes = new Set();
    const attrs = new Map();
    const listeners = new Map();
    const node = {
      tagName: String(tag).toUpperCase(),
      textContent: "",
      disabled: false,
      type: "",
      dataset: {},
      style: {},
      children: [],
      get className() { return [...classes].join(" "); },
      set className(val) {
        classes.clear();
        for (const c of String(val ?? "").split(/\s+/).filter(Boolean)) classes.add(c);
      },
      classList: {
        add: (...items) => items.forEach(c => classes.add(c)),
        remove: (...items) => items.forEach(c => classes.delete(c)),
        contains: c => classes.has(c),
        toggle(c, force) {
          const next = force === undefined ? !classes.has(c) : Boolean(force);
          if (next) classes.add(c); else classes.delete(c);
          return next;
        }
      },
      setAttribute: (k, v) => attrs.set(k, String(v)),
      getAttribute: k => attrs.get(k) ?? null,
      addEventListener: (ev, fn) => {
        const list = listeners.get(ev) ?? [];
        list.push(fn);
        listeners.set(ev, list);
      },
      click: () => (listeners.get("click") ?? []).forEach(fn => fn()),
      append: (...items) => { node.children.push(...items); },
      replaceChildren: (...items) => { node.children = [...items]; }
    };
    return node;
  }

  const storage = new Map();
  const prevDoc = globalThis.document;
  const prevStorage = globalThis.localStorage;
  globalThis.document = {
    createElement: tag => makeNode(tag),
    createTextNode: text => ({ nodeType: 3, textContent: String(text) })
  };
  globalThis.localStorage = {
    getItem: k => storage.get(k) ?? null,
    setItem: (k, v) => storage.set(k, String(v))
  };

  try {
    const future = new Date(Date.now() + 3600_000).toISOString();
    const past = new Date(Date.now() - 3600_000).toISOString();
    const state = {
      checkedAt: new Date().toISOString(),
      services: [
        { id: "grok", name: "Grok", installed: true, authenticated: true, authOk: true, limits: [{ id: "w", title: "7 дней", usedPercent: 100, resetsAt: future }] },
        {
          id: "kimi",
          name: "Kimi",
          installed: true,
          authenticated: true,
          authOk: true,
          limitsStale: true,
          limits: [
            { id: "5h", title: "5 часов", usedPercent: 50, resetsAt: past },
            { id: "7d", title: "7 дней", usedPercent: 25, resetsAt: future }
          ]
        },
        { id: "agy", name: "agy", installed: true, authenticated: true, authOk: true, limits: [{ id: "5h", title: "5 часов", usedPercent: 20, resetsAt: future }] },
        { id: "claude", name: "Claude", installed: true, authenticated: true, authOk: false, limits: [] }
      ]
    };

    assert.equal(serviceTone(state.services[1]), "warn", "stale service gets warn dot even with bars");
    assert.equal(serviceGroupId(state.services[1]), "stale", "stale service stays in stale group even with bars");

    const panelRoot = makeNode("div");
    let changedHandler = null;
    let badgeValue = null;
    const invoked = [];
    const api = {
      signal: new AbortController().signal,
      ui: {
        createSidebarPanel: () => ({ element: panelRoot, setBadge(val) { badgeValue = val; } }),
        showNotification() {}
      },
      host: {
        invoke: async (method) => {
          invoked.push(method);
          return method === "getState" ? state : { started: true };
        },
        on: (ev, fn) => { if (ev === "changed") changedHandler = fn; }
      },
      commands: { register() {} }
    };

    await activate(api);
    assert.equal(badgeValue, "1", "panel badge displays count of 'Лимиты есть'");
    const root = panelRoot.children[0];
    const list = root.children[2];
    assert.equal(list.children.length, 4, "empty groups are omitted");
    assert.deepEqual(
      list.children.map(section => section.dataset.group),
      ["available", "exhausted", "stale", "unauth"]
    );

    const availableCard = list.children[0].children[1].children[0];
    const agyRow = availableCard.children.find(ch => ch.className.includes("ai-limit"));
    assert.equal(agyRow.className, "ai-limit", "80% remaining is healthy (no warn/danger)");
    assert.ok(agyRow.children[0].children[1].textContent.startsWith("ост. 80%"), "displays remaining percentage");
    assert.equal(agyRow.children[1].children[0].style.width, "80%", "battery bar width matches remaining %");

    const exhaustedCard = list.children[1].children[1].children[0];
    const grokRow = exhaustedCard.children.find(ch => ch.className.includes("ai-limit"));
    assert.equal(grokRow.className, "ai-limit danger", "0% remaining gets danger tone");
    assert.ok(grokRow.children[0].children[1].textContent.startsWith("ост. 0%"), "exhausted bar shows 0% left");
    assert.equal(grokRow.children[1].children[0].style.width, "0%", "exhausted bar is empty");

    const staleCard = list.children[2].children[1].children[0];
    assert.ok(staleCard.classList.contains("ai-card-stale"), "stale card marks cached limit rows");
    const staleRows = staleCard.children.filter(ch => ch.className.includes("ai-limit"));
    assert.equal(staleRows.length, 1, "stale card renders non-expired bars and omits expired bars");
    assert.ok(staleRows[0].children[0].children[1].textContent.startsWith("ост. 75%"), "25% used renders 75% left");

    const unauthSection = list.children[3];
    const unauthToggle = unauthSection.children[0];
    assert.equal(unauthSection.classList.contains("collapsed"), false);
    assert.equal(unauthToggle.getAttribute("aria-expanded"), "true");

    unauthToggle.click();
    assert.equal(unauthSection.classList.contains("collapsed"), true);
    assert.equal(unauthToggle.getAttribute("aria-expanded"), "false");
    assert.equal(storage.get("tv-ai-limits-group:unauth"), "1");

    // Trigger host state refresh: collapsed state must remain collapsed and badge reflects available count
    changedHandler({
      ...state,
      services: [
        ...state.services,
        { id: "muse", name: "Muse", installed: true, authenticated: true, authOk: true, limits: [] }
      ]
    });
    assert.equal(badgeValue, "2");
    const refreshedUnauth = list.children[3];
    assert.equal(refreshedUnauth.classList.contains("collapsed"), true);
    assert.equal(refreshedUnauth.children[0].getAttribute("aria-expanded"), "false");

    changedHandler({
      ...state,
      services: [
        {
          id: "mimo",
          name: "MiMo",
          installed: true,
          authenticated: true,
          authOk: true,
          actionId: "connectMimo",
          actionLabel: "Подключить квоты",
          limits: []
        }
      ]
    });
    assert.equal(badgeValue, "1");
    const mimoCard = list.children[0].children[1].children[0];
    const actionBtn = mimoCard.children.find(ch => ch.className === "ai-card-action");
    assert.ok(actionBtn, "MiMo card renders inline connect button");
    assert.equal(actionBtn.textContent, "Подключить квоты");
    actionBtn.click();
    assert.ok(invoked.includes("connectMimo"), "clicking inline button invokes connectMimo");

    changedHandler({
      ...state,
      services: [
        {
          id: "codex",
          name: "Codex",
          installed: true,
          authenticated: true,
          authOk: true,
          limits: [{ id: "5h", title: "5 часов", usedPercent: 65, resetsAt: future }]
        }
      ]
    });
    const warnCard = list.children[0].children[1].children[0];
    const warnRow = warnCard.children.find(ch => ch.className.includes("ai-limit"));
    assert.equal(warnRow.className, "ai-limit warn", "35% remaining gets warn class");
    assert.ok(warnRow.children[0].children[1].textContent.startsWith("ост. 35%"), "65% used shows 35% left");
    assert.equal(warnRow.children[1].children[0].style.width, "35%", "warn bar width matches remaining %");

    changedHandler({
      ...state,
      services: [{ id: "openrouter", name: "OpenRouter", installed: true, authenticated: true, authOk: true,
        limits: [{ id: "key_limit", title: "Лимит ключа ($)", usedPercent: 10 },
          { id: "free_daily_requests", title: "Бесплатные модели (50/50 за день)", usedPercent: 100 }] }]
    });
    const openRouterCard = list.children[0].children[1].children[0];
    const openRouterRows = openRouterCard.children.filter(ch => ch.className.includes("ai-limit"));
    assert.equal(openRouterRows.length, 2, "OpenRouter renders separate paid and free bars");
    assert.equal(openRouterRows[1].children[0].children[0].textContent, "Бесплатные модели (50/50 за день)");
    assert.equal(openRouterRows[1].children[1].children[0].style.width, "0%");
    assert.equal(badgeValue, "1", "exhausting free requests does not mark paid service exhausted");

    changedHandler({ ...state, services: state.services.filter(s => s.id !== "agy") });
    assert.equal(badgeValue, "0", "panel badge shows 0 when no services are in 'Лимиты есть'");
  } finally {
    globalThis.document = prevDoc;
    globalThis.localStorage = prevStorage;
  }
});

test("ai-limits keeps multi-pool service in 'Лимиты есть' when only one pool is exhausted", () => {
  const future = new Date(Date.now() + 3600_000).toISOString();
  // agy: Gemini is free (0% 5h, 39% weekly), Claude/GPT 5h is 100%
  const agyPartial = {
    id: "agy",
    name: "agy",
    installed: true,
    authenticated: true,
    authOk: true,
    limits: [
      { id: "gemini-weekly", title: "Gemini · 7 дней", usedPercent: 39, resetsAt: future },
      { id: "gemini-5h", title: "Gemini · 5 часов", usedPercent: 0, resetsAt: future },
      { id: "3p-weekly", title: "Claude/GPT · 7 дней", usedPercent: 60, resetsAt: future },
      { id: "3p-5h", title: "Claude/GPT · 5 часов", usedPercent: 100, resetsAt: future }
    ]
  };

  assert.equal(isServiceExhausted(agyPartial), false, "Gemini is still available");
  assert.equal(serviceTone(agyPartial), "limited", "tone is limited (orange), not exhausted (red)");
  assert.equal(servicePriority(agyPartial), 0, "priority is 0 (available)");
  assert.equal(serviceGroupId(agyPartial), "available", "agy belongs in 'Лимиты есть'");

  // agy: BOTH Gemini and Claude/GPT pools have a 100% window
  const agyExhausted = {
    id: "agy",
    name: "agy",
    installed: true,
    authenticated: true,
    authOk: true,
    limits: [
      { id: "gemini-weekly", title: "Gemini · 7 дней", usedPercent: 65, resetsAt: future },
      { id: "gemini-5h", title: "Gemini · 5 часов", usedPercent: 100, resetsAt: future },
      { id: "3p-weekly", title: "Claude/GPT · 7 дней", usedPercent: 60, resetsAt: future },
      { id: "3p-5h", title: "Claude/GPT · 5 часов", usedPercent: 100, resetsAt: future }
    ]
  };

  assert.equal(isServiceExhausted(agyExhausted), true, "all pools blocked");
  assert.equal(serviceTone(agyExhausted), "exhausted", "tone is exhausted (red)");
  assert.equal(servicePriority(agyExhausted), 2, "priority is 2 (exhausted)");
  assert.equal(serviceGroupId(agyExhausted), "exhausted", "agy belongs in 'Лимитов нет'");

  // grok: primary 7d is 100%, but on-demand still has balance
  const grokWithOnDemand = {
    id: "grok",
    name: "Grok",
    installed: true,
    authenticated: true,
    authOk: true,
    limits: [
      { id: "primary", title: "7 дней", usedPercent: 100, resetsAt: future },
      { id: "on_demand", title: "Доп. лимит ($5/$50)", usedPercent: 10, resetsAt: future }
    ]
  };

  assert.equal(isServiceExhausted(grokWithOnDemand), false, "on-demand is still available");
  assert.equal(serviceTone(grokWithOnDemand), "limited", "tone is limited (orange)");
  assert.equal(serviceGroupId(grokWithOnDemand), "available", "grok belongs in 'Лимиты есть'");

  const openRouterFreeOnly = { id: "openrouter", installed: true, authenticated: true, authOk: true,
    limits: [{ id: "free_daily_requests", usedPercent: 100 }] };
  assert.equal(isServiceExhausted(openRouterFreeOnly), false, "free requests alone do not describe paid availability");
  assert.equal(serviceTone(openRouterFreeOnly), "limited");
  assert.equal(serviceGroupId(openRouterFreeOnly), "available");
  const openRouterKeyExhausted = { ...openRouterFreeOnly, limits: [...openRouterFreeOnly.limits, { id: "key_limit", usedPercent: 100 }] };
  assert.equal(isServiceExhausted(openRouterKeyExhausted), true, "exhausted key cap blocks the service");

  // grok: primary 7d is 100%, no on-demand
  const grokOnly = {
    id: "grok",
    name: "Grok",
    installed: true,
    authenticated: true,
    authOk: true,
    limits: [
      { id: "primary", title: "7 дней", usedPercent: 100, resetsAt: future }
    ]
  };

  assert.equal(isServiceExhausted(grokOnly), true, "primary limit reached");
  assert.equal(serviceTone(grokOnly), "exhausted", "tone is exhausted (red)");
  assert.equal(serviceGroupId(grokOnly), "exhausted", "grok belongs in 'Лимитов нет'");
});

test("ai-limits converts usedPercent to clamped remaining percentages with explicit labels", () => {
  assert.equal(remainingPercent(0), 100);
  assert.equal(remainingPercent(37.4), 62.6);
  assert.equal(remainingPercent(100), 0);
  assert.equal(remainingPercent(120), 0);
  assert.equal(remainingPercent(-5), 100);
  assert.equal(remainingPercent(null), null);

  assert.equal(formatRemainingPercent(100), "ост. 100%");
  assert.equal(formatRemainingPercent(0.3), "ост. 1%");
  assert.equal(formatRemainingPercent(0), "ост. 0%");
  assert.equal(formatRemainingPercent(null), "");
});

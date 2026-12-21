<script setup lang="ts">
import { ref, computed } from 'vue';

interface PulseInitialData {
  period: string;
  period_label: string;
  cards: Record<string, any>;
  custom_cards?: Array<{ name: string; title: string; data: any }>;
}

const props = defineProps<{
  basePath: string;
  period: string;
  csrfToken: string;
  initialData: PulseInitialData;
}>();

const currentPeriod = ref(props.period || '1_hour');
const data = ref<PulseInitialData>(props.initialData);
const darkMode = ref(false);
const usageTab = ref<'requests' | 'slow_requests' | 'jobs'>('requests');
const sortOrders = ref<Record<string, 'max' | 'count'>>({
  'slow-requests': 'max',
  'slow-queries': 'max',
  'slow-jobs': 'max',
  'slow-outgoing-requests': 'max',
});
const loading = ref(false);

const periods = [
  { slug: '1_hour', label: '1h' },
  { slug: '6_hours', label: '6h' },
  { slug: '24_hours', label: '24h' },
  { slug: '7_days', label: '7d' },
];

const cards = computed(() => data.value?.cards || {});
const customCards = computed(() => data.value?.custom_cards || []);

async function selectPeriod(slug: string) {
  currentPeriod.value = slug;
  loading.value = true;
  try {
    const res = await fetch(
      `${props.basePath}/pulse-api/cards?period=${encodeURIComponent(slug)}&usage_type=${encodeURIComponent(usageTab.value)}`,
      { headers: { Accept: 'application/json' } }
    );
    if (res.ok) {
      data.value = await res.json();
    }
  } finally {
    loading.value = false;
  }
}

async function selectUsageTab(tab: 'requests' | 'slow_requests' | 'jobs') {
  usageTab.value = tab;
  const res = await fetch(
    `${props.basePath}/pulse-api/cards/usage?period=${encodeURIComponent(currentPeriod.value)}&type=${encodeURIComponent(tab)}`,
    { headers: { Accept: 'application/json' } }
  );
  if (res.ok && data.value?.cards) {
    data.value.cards.usage = await res.json();
  }
}

async function toggleSort(card: string, order: 'max' | 'count') {
  sortOrders.value[card] = order;
  const res = await fetch(
    `${props.basePath}/pulse-api/cards/${encodeURIComponent(card)}?period=${encodeURIComponent(currentPeriod.value)}&order=${encodeURIComponent(order)}`,
    { headers: { Accept: 'application/json' } }
  );
  if (res.ok && data.value?.cards) {
    data.value.cards[card] = await res.json();
  }
}

function formatLatest(ts: number | undefined): string {
  if (!ts) return '';
  return new Date(ts * 1000).toISOString().replace('T', ' ').slice(0, 19) + 'Z';
}

async function clearPulse() {
  const res = await fetch(`${props.basePath}/pulse-api/clear`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/json',
      'X-CSRF-TOKEN': props.csrfToken,
    },
    body: JSON.stringify({}),
  });
  if (res.ok) {
    await selectPeriod(currentPeriod.value);
  }
}

function formatMs(val: number | undefined): string {
  if (val === undefined || val === null) return '0ms';
  return `${Math.round(val)}ms`;
}
</script>

<template>
  <div :class="darkMode ? 'bg-slate-950 text-slate-100' : 'bg-slate-50 text-slate-900'" class="min-h-screen">
    <header :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'" class="border-b px-6 py-4 flex items-center justify-between">
      <div class="flex items-center gap-3">
        <span class="inline-block w-3 h-3 rounded-full bg-indigo-500"></span>
        <h1 class="text-lg font-semibold tracking-tight">LaraNet Pulse</h1>
      </div>
      <div class="flex items-center gap-2">
        <div class="inline-flex rounded-md border border-slate-300 dark:border-slate-700 overflow-hidden" role="group" aria-label="Period selector">
          <button
            v-for="p in periods"
            :key="p.slug"
            type="button"
            :data-period="p.slug"
            @click="selectPeriod(p.slug)"
            :class="[
              'px-3 py-1.5 text-xs font-medium cursor-pointer',
              currentPeriod === p.slug
                ? 'bg-indigo-600 text-white'
                : darkMode ? 'bg-slate-800 text-slate-300 hover:bg-slate-700' : 'bg-white text-slate-700 hover:bg-slate-100'
            ]"
          >
            {{ p.label }}
          </button>
        </div>
        <button
          type="button"
          data-testid="pulse-theme-toggle"
          @click="darkMode = !darkMode"
          class="px-3 py-1.5 text-xs font-medium rounded-md border border-slate-300 dark:border-slate-700 cursor-pointer"
        >
          {{ darkMode ? 'Light' : 'Dark' }}
        </button>
        <button
          type="button"
          data-testid="pulse-clear-btn"
          @click="clearPulse"
          class="px-3 py-1.5 text-xs font-medium rounded-md bg-rose-600 text-white hover:bg-rose-700 cursor-pointer"
        >
          Clear
        </button>
      </div>
    </header>

    <main class="max-w-7xl mx-auto p-6 grid grid-cols-1 lg:grid-cols-12 gap-6">
      <!-- 1. Servers -->
      <section data-card="servers" :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'" class="lg:col-span-12 rounded-xl border p-5 shadow-xs">
        <h2 class="text-sm font-semibold uppercase tracking-wider text-slate-500 mb-3">Servers</h2>
        <div v-if="cards.servers?.servers?.length" class="grid grid-cols-1 md:grid-cols-3 gap-4">
          <div v-for="srv in cards.servers.servers" :key="srv.slug" class="rounded-lg border border-slate-200 dark:border-slate-800 p-3">
            <div class="font-medium text-sm mb-2">{{ srv.name }}</div>
            <div class="text-xs text-slate-500 flex justify-between mb-2">
              <span>CPU: <strong>{{ srv.cpu }}%</strong></span>
              <span>Memory: <strong>{{ srv.memory_used }} / {{ srv.memory_total }} MB</strong></span>
            </div>
            <div v-if="srv.storage?.length" class="space-y-1 text-xs text-slate-500">
              <div v-for="m in srv.storage" :key="m.directory" class="flex justify-between font-mono">
                <span class="truncate">{{ m.directory }}</span>
                <span>{{ m.used }} / {{ m.total }} MB</span>
              </div>
            </div>
          </div>
        </div>
        <p v-else class="text-xs text-slate-400">No server telemetry recorded yet. Run <code>pulse:check</code>.</p>
      </section>

      <!-- 2. Application Usage -->
      <section data-card="usage" :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'" class="lg:col-span-4 rounded-xl border p-5 shadow-xs">
        <div class="flex items-center justify-between mb-3">
          <h2 class="text-sm font-semibold uppercase tracking-wider text-slate-500">Application Usage</h2>
          <div class="flex gap-1 text-xs">
            <button type="button" @click="selectUsageTab('requests')" :class="usageTab === 'requests' ? 'font-bold text-indigo-600' : 'text-slate-500'">Requests</button>
            <button type="button" @click="selectUsageTab('slow_requests')" :class="usageTab === 'slow_requests' ? 'font-bold text-indigo-600' : 'text-slate-500'">Slow</button>
            <button type="button" @click="selectUsageTab('jobs')" :class="usageTab === 'jobs' ? 'font-bold text-indigo-600' : 'text-slate-500'">Jobs</button>
          </div>
        </div>
        <ul v-if="cards.usage?.items?.length" class="divide-y divide-slate-200 dark:divide-slate-800 text-sm">
          <li v-for="u in cards.usage.items" :key="u.id" class="py-2 flex items-center justify-between">
            <div>
              <div class="font-medium">{{ u.name }}</div>
              <div v-if="u.extra" class="text-xs text-slate-500">{{ u.extra }}</div>
            </div>
            <span class="font-mono text-xs font-semibold">{{ u.count }}</span>
          </li>
        </ul>
        <p v-else class="text-xs text-slate-400">No user activity recorded.</p>
      </section>

      <!-- 3. Queues -->
      <section data-card="queues" :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'" class="lg:col-span-4 rounded-xl border p-5 shadow-xs">
        <h2 class="text-sm font-semibold uppercase tracking-wider text-slate-500 mb-3">Queues</h2>
        <div v-if="cards.queues?.queues?.length" class="space-y-2 text-xs">
          <div v-for="q in cards.queues.queues" :key="q.queue" class="flex items-center justify-between border-b border-slate-100 dark:border-slate-800 pb-2">
            <span class="font-mono truncate">{{ q.queue }}</span>
            <span class="flex gap-2 font-mono">
              <span title="Queued">Q:{{ q.queued }}</span>
              <span title="Processing">Pr:{{ q.processing }}</span>
              <span title="Processed" class="text-emerald-600">P:{{ q.processed }}</span>
              <span title="Released" class="text-amber-600">R:{{ q.released }}</span>
              <span title="Failed" class="text-rose-600">F:{{ q.failed }}</span>
            </span>
          </div>
        </div>
        <p v-else class="text-xs text-slate-400">No queue activity recorded.</p>
      </section>

      <!-- 4. Cache -->
      <section data-card="cache" :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'" class="lg:col-span-4 rounded-xl border p-5 shadow-xs">
        <h2 class="text-sm font-semibold uppercase tracking-wider text-slate-500 mb-3">Cache</h2>
        <div class="flex gap-4 text-xs mb-3">
          <span>Hits: <strong>{{ cards.cache?.hits ?? 0 }}</strong></span>
          <span>Misses: <strong>{{ cards.cache?.misses ?? 0 }}</strong></span>
          <span>Hit Rate: <strong>{{ cards.cache?.hit_rate ?? 0 }}%</strong></span>
        </div>
        <ul v-if="cards.cache?.keys?.length" class="divide-y divide-slate-200 dark:divide-slate-800 text-xs">
          <li v-for="k in cards.cache.keys" :key="k.key" class="py-1.5 flex justify-between gap-2">
            <span class="font-mono truncate">{{ k.key }}</span>
            <span class="font-mono shrink-0">{{ k.hits }}/{{ k.misses }}</span>
          </li>
        </ul>
        <p v-else class="text-xs text-slate-400">No cache interactions recorded.</p>
      </section>

      <!-- 5. Slow Requests -->
      <section data-card="slow-requests" :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'" class="lg:col-span-6 rounded-xl border p-5 shadow-xs">
        <div class="flex items-center justify-between mb-3">
          <h2 class="text-sm font-semibold uppercase tracking-wider text-slate-500">Slow Requests</h2>
          <div class="flex gap-1 text-xs">
            <button type="button" @click="toggleSort('slow-requests', 'max')" :class="sortOrders['slow-requests'] === 'max' ? 'font-bold text-indigo-600' : 'text-slate-500'">Slowest</button>
            <button type="button" @click="toggleSort('slow-requests', 'count')" :class="sortOrders['slow-requests'] === 'count' ? 'font-bold text-indigo-600' : 'text-slate-500'">Count</button>
          </div>
        </div>
        <ul v-if="cards['slow-requests']?.items?.length" class="divide-y divide-slate-200 dark:divide-slate-800 text-xs">
          <li v-for="(item, idx) in cards['slow-requests'].items" :key="idx" class="py-2 flex justify-between gap-2">
            <div class="truncate">
              <div class="font-mono truncate"><strong>{{ item.method }}</strong> {{ item.uri }}</div>
              <div v-if="item.action" class="text-slate-500 truncate">{{ item.action }}</div>
            </div>
            <span class="font-mono shrink-0">{{ formatMs(item.slowest) }} ({{ item.count }})</span>
          </li>
        </ul>
        <p v-else class="text-xs text-slate-400">No slow requests recorded.</p>
      </section>

      <!-- 6. Slow Queries -->
      <section data-card="slow-queries" :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'" class="lg:col-span-6 rounded-xl border p-5 shadow-xs">
        <div class="flex items-center justify-between mb-3">
          <h2 class="text-sm font-semibold uppercase tracking-wider text-slate-500">Slow Queries</h2>
          <div class="flex gap-1 text-xs">
            <button type="button" @click="toggleSort('slow-queries', 'max')" :class="sortOrders['slow-queries'] === 'max' ? 'font-bold text-indigo-600' : 'text-slate-500'">Slowest</button>
            <button type="button" @click="toggleSort('slow-queries', 'count')" :class="sortOrders['slow-queries'] === 'count' ? 'font-bold text-indigo-600' : 'text-slate-500'">Count</button>
          </div>
        </div>
        <ul v-if="cards['slow-queries']?.items?.length" class="divide-y divide-slate-200 dark:divide-slate-800 text-xs">
          <li v-for="(item, idx) in cards['slow-queries'].items" :key="idx" class="py-2 flex justify-between gap-2">
            <div class="truncate">
              <div class="font-mono truncate">{{ item.sql }}</div>
              <div v-if="item.location" class="text-slate-500 truncate">{{ item.location }}</div>
            </div>
            <span class="font-mono shrink-0">{{ formatMs(item.slowest) }} ({{ item.count }})</span>
          </li>
        </ul>
        <p v-else class="text-xs text-slate-400">No slow queries recorded.</p>
      </section>

      <!-- 7. Exceptions -->
      <section data-card="exceptions" :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'" class="lg:col-span-6 rounded-xl border p-5 shadow-xs">
        <h2 class="text-sm font-semibold uppercase tracking-wider text-slate-500 mb-3">Exceptions</h2>
        <ul v-if="cards.exceptions?.items?.length" class="divide-y divide-slate-200 dark:divide-slate-800 text-xs">
          <li v-for="(item, idx) in cards.exceptions.items" :key="idx" class="py-2 flex justify-between gap-2">
            <div class="truncate">
              <div class="font-mono font-semibold text-rose-600 truncate">{{ item.class }}</div>
              <div v-if="item.location" class="text-slate-500 truncate">{{ item.location }}</div>
              <div v-if="item.latest" class="text-slate-400 text-[11px]">{{ formatLatest(item.latest) }}</div>
            </div>
            <span class="font-mono shrink-0">{{ item.count }}</span>
          </li>
        </ul>
        <p v-else class="text-xs text-slate-400">No exceptions recorded.</p>
      </section>

      <!-- 8. Slow Jobs -->
      <section data-card="slow-jobs" :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'" class="lg:col-span-6 rounded-xl border p-5 shadow-xs">
        <h2 class="text-sm font-semibold uppercase tracking-wider text-slate-500 mb-3">Slow Jobs</h2>
        <ul v-if="cards['slow-jobs']?.items?.length" class="divide-y divide-slate-200 dark:divide-slate-800 text-xs">
          <li v-for="(item, idx) in cards['slow-jobs'].items" :key="idx" class="py-2 flex justify-between gap-2">
            <span class="font-mono truncate">{{ item.job }}</span>
            <span class="font-mono shrink-0">{{ formatMs(item.slowest) }} ({{ item.count }})</span>
          </li>
        </ul>
        <p v-else class="text-xs text-slate-400">No slow jobs recorded.</p>
      </section>

      <!-- 9. Slow Outgoing Requests -->
      <section data-card="slow-outgoing-requests" :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'" class="lg:col-span-12 rounded-xl border p-5 shadow-xs">
        <h2 class="text-sm font-semibold uppercase tracking-wider text-slate-500 mb-3">Slow Outgoing Requests</h2>
        <ul v-if="cards['slow-outgoing-requests']?.items?.length" class="divide-y divide-slate-200 dark:divide-slate-800 text-xs">
          <li v-for="(item, idx) in cards['slow-outgoing-requests'].items" :key="idx" class="py-2 flex justify-between gap-2">
            <span class="font-mono truncate"><strong>{{ item.method }}</strong> {{ item.uri }}</span>
            <span class="font-mono shrink-0">{{ formatMs(item.slowest) }} ({{ item.count }})</span>
          </li>
        </ul>
        <p v-else class="text-xs text-slate-400">No slow outgoing requests recorded.</p>
      </section>

      <!-- Custom Cards -->
      <section
        v-for="cc in customCards"
        :key="cc.name"
        :data-card="cc.name"
        :class="darkMode ? 'bg-slate-900 border-slate-800' : 'bg-white border-slate-200'"
        class="lg:col-span-6 rounded-xl border p-5 shadow-xs"
      >
        <h2 class="text-sm font-semibold uppercase tracking-wider text-slate-500 mb-3">{{ cc.title }}</h2>
        <pre class="text-xs font-mono overflow-x-auto">{{ JSON.stringify(cc.data, null, 2) }}</pre>
      </section>
    </main>
  </div>
</template>

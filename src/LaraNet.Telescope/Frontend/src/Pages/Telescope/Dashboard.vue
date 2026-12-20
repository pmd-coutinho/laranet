<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue';
import { Link, router } from '@inertiajs/vue3';

interface EntryDto {
  sequence: number;
  id: string;
  batch_id: string;
  type: string;
  family_hash?: string | null;
  content: Record<string, unknown>;
  tags: string[];
  created_at: string;
  occurrences?: number | null;
}

const props = defineProps<{
  path: string;
  screen: string;
  entryId: string;
  recording: boolean;
  nightMode: boolean;
  environment: string;
  csrfToken: string;
}>();

const screens = [
  { key: 'requests', label: 'Requests', type: 'request' },
  { key: 'commands', label: 'Commands', type: 'command' },
  { key: 'schedule', label: 'Schedule', type: 'schedule' },
  { key: 'jobs', label: 'Jobs', type: 'job' },
  { key: 'batches', label: 'Batches', type: 'batch' },
  { key: 'cache', label: 'Cache', type: 'cache' },
  { key: 'dumps', label: 'Dumps', type: 'dump' },
  { key: 'events', label: 'Events', type: 'event' },
  { key: 'exceptions', label: 'Exceptions', type: 'exception' },
  { key: 'gates', label: 'Gates', type: 'gate' },
  { key: 'logs', label: 'Logs', type: 'log' },
  { key: 'mail', label: 'Mail', type: 'mail' },
  { key: 'models', label: 'Models', type: 'model' },
  { key: 'notifications', label: 'Notifications', type: 'notification' },
  { key: 'queries', label: 'Queries', type: 'query' },
  { key: 'redis', label: 'Redis', type: 'redis' },
  { key: 'views', label: 'Views', type: 'view' },
  { key: 'client-requests', label: 'HTTP Client', type: 'client_request' },
  { key: 'monitoring', label: 'Monitoring', type: 'monitoring' },
] as const;

const basePath = computed(() => '/' + props.path.replace(/^\/+|\/+$/g, ''));
const apiBase = computed(() => `${basePath.value}/telescope-api`);

const isRecording = ref(props.recording);
const dark = ref(props.nightMode);
const loading = ref(false);
const errorMessage = ref('');
const tagFilter = ref('');
const entries = ref<EntryDto[]>([]);
const selectedEntry = ref<EntryDto | null>(null);
const batchEntries = ref<EntryDto[]>([]);
const monitoredTags = ref<string[]>([]);
const newMonitorTag = ref('');
const hasMore = ref(false);

const currentScreenMeta = computed(
  () => screens.find((s) => s.key === props.screen) ?? screens[0],
);

const typeToScreen: Record<string, string> = Object.fromEntries(
  screens.map((s) => [s.type, s.key]),
);

function getCsrfToken(): string {
  const meta = document.querySelector('meta[name="csrf-token"]')?.getAttribute('content');
  return meta || props.csrfToken || '';
}

async function apiFetch<T>(url: string, init?: RequestInit): Promise<T> {
  const headers: Record<string, string> = {
    Accept: 'application/json',
    'X-Requested-With': 'XMLHttpRequest',
    'X-CSRF-TOKEN': getCsrfToken(),
    ...(init?.headers as Record<string, string> | undefined),
  };
  if (init?.body && !headers['Content-Type']) {
    headers['Content-Type'] = 'application/json';
  }
  const resp = await fetch(url, { ...init, headers, credentials: 'same-origin' });
  if (!resp.ok) {
    throw new Error(`HTTP ${resp.status}`);
  }
  return (await resp.json()) as T;
}

async function loadEntries(before?: number) {
  if (props.screen === 'monitoring') {
    await loadMonitoredTags();
    return;
  }
  loading.value = true;
  errorMessage.value = '';
  try {
    const body: Record<string, unknown> = { take: 50 };
    if (before !== undefined) body.before = before;
    if (tagFilter.value.trim()) body.tag = tagFilter.value.trim();

    const data = await apiFetch<{ entries: EntryDto[]; status: string }>(
      `${apiBase.value}/${encodeURIComponent(props.screen)}`,
      { method: 'POST', body: JSON.stringify(body) },
    );
    isRecording.value = data.status === 'enabled';
    if (before !== undefined) {
      entries.value = [...entries.value, ...data.entries];
    } else {
      entries.value = data.entries;
    }
    hasMore.value = data.entries.length >= 50;
  } catch (err) {
    errorMessage.value = err instanceof Error ? err.message : 'Failed to load entries';
  } finally {
    loading.value = false;
  }
}

async function loadDetail(id: string) {
  loading.value = true;
  errorMessage.value = '';
  try {
    const data = await apiFetch<{ entry: EntryDto; batch: EntryDto[] }>(
      `${apiBase.value}/${encodeURIComponent(props.screen)}/${encodeURIComponent(id)}`,
    );
    selectedEntry.value = data.entry;
    batchEntries.value = data.batch ?? [];
  } catch (err) {
    errorMessage.value = err instanceof Error ? err.message : 'Failed to load entry';
  } finally {
    loading.value = false;
  }
}

async function loadMonitoredTags() {
  loading.value = true;
  errorMessage.value = '';
  try {
    const data = await apiFetch<{ tags: string[] }>(`${apiBase.value}/monitored-tags`);
    monitoredTags.value = data.tags;
  } catch (err) {
    errorMessage.value = err instanceof Error ? err.message : 'Failed to load monitored tags';
  } finally {
    loading.value = false;
  }
}

async function toggleRecording() {
  const data = await apiFetch<{ recording: boolean }>(`${apiBase.value}/toggle-recording`, {
    method: 'POST',
    body: JSON.stringify({}),
  });
  isRecording.value = data.recording;
}

async function clearEntries() {
  await apiFetch(`${apiBase.value}/entries`, { method: 'DELETE' });
  entries.value = [];
  selectedEntry.value = null;
  batchEntries.value = [];
}

async function addMonitoredTag() {
  const tag = newMonitorTag.value.trim();
  if (!tag) return;
  await apiFetch(`${apiBase.value}/monitored-tags`, {
    method: 'POST',
    body: JSON.stringify({ tag }),
  });
  newMonitorTag.value = '';
  await loadMonitoredTags();
}

async function removeMonitoredTag(tag: string) {
  await apiFetch(`${apiBase.value}/monitored-tags/delete`, {
    method: 'POST',
    body: JSON.stringify({ tag }),
  });
  await loadMonitoredTags();
}

async function resolveException(id: string) {
  await apiFetch(`${apiBase.value}/exceptions/${encodeURIComponent(id)}`, {
    method: 'PUT',
    body: JSON.stringify({}),
  });
  await loadDetail(id);
}

function toggleDark() {
  dark.value = !dark.value;
  document.documentElement.classList.toggle('dark', dark.value);
}

function filterByTag(tag: string) {
  tagFilter.value = tag;
  if (props.entryId) {
    router.visit(`${basePath.value}/${props.screen}`);
  } else {
    void loadEntries();
  }
}

function str(val: unknown): string {
  if (val === null || val === undefined) return '';
  if (typeof val === 'string') return val;
  if (typeof val === 'number' || typeof val === 'boolean') return String(val);
  return JSON.stringify(val);
}

function prettyJson(val: unknown): string {
  try {
    return JSON.stringify(val, null, 2);
  } catch {
    return String(val);
  }
}

function entrySummary(entry: EntryDto): string {
  const c = entry.content;
  switch (entry.type) {
    case 'request':
      return `${str(c.method)} ${str(c.uri)}`;
    case 'query':
      return str(c.sql);
    case 'exception':
      return `${str(c.class)}: ${str(c.message)}`;
    case 'log':
      return `[${str(c.level)}] ${str(c.message)}`;
    case 'mail':
      return str(c.subject) || str(c.mailable);
    case 'notification':
      return `${str(c.notification)} via ${str(c.channel)}`;
    case 'job':
      return `${str(c.name)} (${str(c.status)})`;
    case 'batch':
      return `${str(c.name) || str(c.id)} (${str(c.totalJobs)} jobs)`;
    case 'command':
      return `${str(c.command)} (exit ${str(c.exit_code)})`;
    case 'schedule':
      return `${str(c.command)} [${str(c.expression)}]`;
    case 'cache':
      return `${str(c.type)} ${str(c.key)}`;
    case 'redis':
      return str(c.command);
    case 'event':
      return str(c.name);
    case 'gate':
      return `${str(c.ability)} -> ${str(c.result)}`;
    case 'model':
      return `${str(c.action)} ${str(c.model)}`;
    case 'view':
      return str(c.name);
    case 'client_request':
      return `${str(c.method)} ${str(c.uri)} (${str(c.response_status)})`;
    case 'dump':
      return str(c.dump);
    default:
      return entry.id;
  }
}

function entryBadge(entry: EntryDto): string {
  const c = entry.content;
  switch (entry.type) {
    case 'request':
      return str(c.response_status);
    case 'query':
      return c.slow ? `SLOW ${str(c.time)}ms` : `${str(c.time)}ms`;
    case 'log':
      return str(c.level).toUpperCase();
    case 'gate':
      return str(c.result).toUpperCase();
    case 'cache':
      return str(c.type).toUpperCase();
    case 'job':
      return str(c.status).toUpperCase();
    case 'client_request':
      return str(c.response_status) || 'ERR';
    default:
      return entry.type;
  }
}

async function refresh() {
  selectedEntry.value = null;
  batchEntries.value = [];
  if (props.entryId) {
    await loadDetail(props.entryId);
  } else {
    await loadEntries();
  }
}

onMounted(() => {
  document.documentElement.classList.toggle('dark', dark.value);
  void refresh();
});

watch(
  () => [props.screen, props.entryId],
  () => {
    void refresh();
  },
);
</script>

<template>
  <div class="min-h-screen bg-slate-50 text-slate-900 dark:bg-slate-950 dark:text-slate-100 flex">
    <!-- Sidebar -->
    <aside class="w-56 shrink-0 border-r border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 p-4 flex flex-col gap-1">
      <div class="flex items-center justify-between mb-4 px-2">
        <span class="font-bold text-lg tracking-tight text-indigo-600 dark:text-indigo-400">Telescope</span>
        <span class="text-xs px-2 py-0.5 rounded bg-slate-100 dark:bg-slate-800 text-slate-600 dark:text-slate-300">{{ environment }}</span>
      </div>
      <nav aria-label="Telescope watchers" class="flex flex-col gap-0.5">
        <Link
          v-for="item in screens"
          :key="item.key"
          :href="`${basePath}/${item.key}`"
          :data-screen="item.key"
          class="px-3 py-1.5 rounded text-sm font-medium transition-colors"
          :class="screen === item.key
            ? 'bg-indigo-50 text-indigo-700 dark:bg-indigo-950 dark:text-indigo-300'
            : 'text-slate-600 hover:bg-slate-100 dark:text-slate-400 dark:hover:bg-slate-800'"
        >
          {{ item.label }}
        </Link>
      </nav>
    </aside>

    <!-- Main -->
    <div class="flex-1 flex flex-col min-w-0">
      <header class="h-14 border-b border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 px-6 flex items-center justify-between gap-4">
        <div class="flex items-center gap-3 flex-1 max-w-md">
          <input
            v-model="tagFilter"
            type="search"
            placeholder="Filter by tag..."
            aria-label="Filter by tag"
            class="w-full px-3 py-1.5 text-sm rounded border border-slate-300 dark:border-slate-700 bg-white dark:bg-slate-800"
            @keyup.enter="loadEntries()"
          />
          <button
            type="button"
            class="px-3 py-1.5 text-sm rounded bg-slate-100 dark:bg-slate-800 hover:bg-slate-200 dark:hover:bg-slate-700"
            @click="refresh()"
          >
            Refresh
          </button>
        </div>

        <div class="flex items-center gap-2">
          <button
            type="button"
            data-testid="toggle-recording"
            class="px-3 py-1.5 text-xs font-semibold rounded"
            :class="isRecording
              ? 'bg-emerald-100 text-emerald-800 dark:bg-emerald-950 dark:text-emerald-300'
              : 'bg-amber-100 text-amber-800 dark:bg-amber-950 dark:text-amber-300'"
            @click="toggleRecording()"
          >
            {{ isRecording ? 'Recording' : 'Paused' }}
          </button>
          <button
            type="button"
            data-testid="clear-entries"
            class="px-3 py-1.5 text-xs font-semibold rounded bg-rose-100 text-rose-800 dark:bg-rose-950 dark:text-rose-300 hover:bg-rose-200"
            @click="clearEntries()"
          >
            Clear
          </button>
          <button
            type="button"
            data-testid="toggle-dark"
            class="px-3 py-1.5 text-xs rounded bg-slate-100 dark:bg-slate-800"
            @click="toggleDark()"
          >
            {{ dark ? 'Light' : 'Night' }}
          </button>
        </div>
      </header>

      <main class="p-6 flex-1 overflow-auto">
        <div v-if="errorMessage" class="mb-4 p-3 rounded bg-rose-50 dark:bg-rose-950 text-rose-700 dark:text-rose-300 text-sm">
          {{ errorMessage }}
        </div>

        <!-- Monitoring Screen -->
        <section v-if="screen === 'monitoring'" class="space-y-4 max-w-2xl">
          <h1 class="text-xl font-semibold">Monitored Tags</h1>
          <form class="flex gap-2" @submit.prevent="addMonitoredTag()">
            <input
              v-model="newMonitorTag"
              type="text"
              placeholder="e.g. Auth:42 or slow"
              class="flex-1 px-3 py-1.5 text-sm rounded border border-slate-300 dark:border-slate-700 bg-white dark:bg-slate-800"
            />
            <button type="submit" class="px-4 py-1.5 text-sm font-medium rounded bg-indigo-600 text-white hover:bg-indigo-700">
              Monitor
            </button>
          </form>
          <ul class="divide-y divide-slate-200 dark:divide-slate-800 bg-white dark:bg-slate-900 rounded border border-slate-200 dark:border-slate-800">
            <li v-if="monitoredTags.length === 0" class="p-4 text-sm text-slate-500">No monitored tags yet.</li>
            <li v-for="tag in monitoredTags" :key="tag" class="p-3 flex items-center justify-between">
              <span class="font-mono text-sm">{{ tag }}</span>
              <button
                type="button"
                class="text-xs px-2 py-1 rounded bg-rose-100 text-rose-700 dark:bg-rose-950 dark:text-rose-300"
                @click="removeMonitoredTag(tag)"
              >
                Stop Monitoring
              </button>
            </li>
          </ul>
        </section>

        <!-- Detail Screen -->
        <section v-else-if="entryId && selectedEntry" class="space-y-6">
          <div class="flex items-center justify-between">
            <div>
              <Link :href="`${basePath}/${screen}`" class="text-xs text-indigo-600 dark:text-indigo-400 hover:underline">
                &larr; Back to {{ currentScreenMeta.label }}
              </Link>
              <h1 class="text-xl font-semibold mt-1">{{ currentScreenMeta.label }} Details</h1>
            </div>
            <div class="flex items-center gap-2">
              <button
                v-if="selectedEntry.type === 'exception'"
                type="button"
                class="px-3 py-1.5 text-xs font-medium rounded bg-emerald-600 text-white"
                @click="resolveException(selectedEntry.id)"
              >
                Mark Resolved
              </button>
              <a
                v-if="selectedEntry.type === 'mail'"
                :href="`${apiBase}/mail/${encodeURIComponent(selectedEntry.id)}/download`"
                class="px-3 py-1.5 text-xs font-medium rounded bg-indigo-600 text-white"
              >
                Download .eml
              </a>
            </div>
          </div>

          <!-- Metadata card -->
          <div class="bg-white dark:bg-slate-900 rounded border border-slate-200 dark:border-slate-800 p-4 space-y-2 text-sm">
            <div><span class="font-medium text-slate-500">ID:</span> <span class="font-mono">{{ selectedEntry.id }}</span></div>
            <div><span class="font-medium text-slate-500">Batch:</span> <span class="font-mono">{{ selectedEntry.batch_id }}</span></div>
            <div><span class="font-medium text-slate-500">Time:</span> {{ selectedEntry.created_at }}</div>
            <div v-if="selectedEntry.tags.length > 0" class="flex flex-wrap gap-1.5 pt-1">
              <button
                v-for="tag in selectedEntry.tags"
                :key="tag"
                type="button"
                class="text-xs px-2 py-0.5 rounded bg-indigo-50 text-indigo-700 dark:bg-indigo-950 dark:text-indigo-300 font-mono"
                @click="filterByTag(tag)"
              >
                {{ tag }}
              </button>
            </div>
          </div>

          <!-- Sandboxed Mail HTML Preview (strict sandbox="" prevents scripts) -->
          <div v-if="selectedEntry.type === 'mail'" class="bg-white dark:bg-slate-900 rounded border border-slate-200 dark:border-slate-800 p-4 space-y-2">
            <h2 class="text-sm font-semibold">Mail Preview (Sandboxed)</h2>
            <iframe
              data-testid="mail-preview-iframe"
              sandbox=""
              :src="`${apiBase}/mail/${encodeURIComponent(selectedEntry.id)}/preview`"
              title="Mail HTML Preview"
              class="w-full h-96 border border-slate-200 dark:border-slate-700 rounded bg-white"
            ></iframe>
          </div>

          <!-- Entry Payload (strictly text-interpolated, never v-html) -->
          <div class="bg-white dark:bg-slate-900 rounded border border-slate-200 dark:border-slate-800 p-4">
            <h2 class="text-sm font-semibold mb-2">Content</h2>
            <pre data-testid="entry-content" class="text-xs overflow-x-auto whitespace-pre-wrap break-all bg-slate-50 dark:bg-slate-950 p-3 rounded">{{ prettyJson(selectedEntry.content) }}</pre>
          </div>

          <!-- Related Batch Entries -->
          <div v-if="batchEntries.length > 1" class="bg-white dark:bg-slate-900 rounded border border-slate-200 dark:border-slate-800 p-4 space-y-2">
            <h2 class="text-sm font-semibold">Related Entries in Batch ({{ batchEntries.length }})</h2>
            <ul class="divide-y divide-slate-200 dark:divide-slate-800 text-sm">
              <li v-for="rel in batchEntries" :key="rel.id" class="py-2 flex items-center justify-between gap-4">
                <div class="min-w-0 truncate">
                  <span class="text-xs uppercase font-semibold px-1.5 py-0.5 rounded bg-slate-100 dark:bg-slate-800 mr-2">{{ rel.type }}</span>
                  <span class="font-mono text-xs">{{ entrySummary(rel) }}</span>
                </div>
                <Link
                  :href="`${basePath}/${typeToScreen[rel.type] || 'requests'}/${rel.id}`"
                  class="text-xs text-indigo-600 dark:text-indigo-400 shrink-0 hover:underline"
                >
                  View
                </Link>
              </li>
            </ul>
          </div>
        </section>

        <!-- Index List Screen -->
        <section v-else class="space-y-4">
          <div class="flex items-center justify-between">
            <h1 class="text-xl font-semibold">{{ currentScreenMeta.label }}</h1>
            <span v-if="loading" class="text-xs text-slate-500">Loading...</span>
          </div>

          <div class="bg-white dark:bg-slate-900 rounded border border-slate-200 dark:border-slate-800 overflow-hidden">
            <table class="w-full text-left text-sm">
              <thead class="bg-slate-50 dark:bg-slate-800/50 border-b border-slate-200 dark:border-slate-800 text-xs uppercase text-slate-500">
                <tr>
                  <th class="px-4 py-2.5 w-28">Status</th>
                  <th class="px-4 py-2.5">Details</th>
                  <th class="px-4 py-2.5 w-48">Happened</th>
                  <th class="px-4 py-2.5 w-16"></th>
                </tr>
              </thead>
              <tbody class="divide-y divide-slate-200 dark:divide-slate-800">
                <tr v-if="!loading && entries.length === 0">
                  <td colspan="4" class="px-4 py-8 text-center text-slate-500">
                    No {{ currentScreenMeta.label.toLowerCase() }} recorded yet.
                  </td>
                </tr>
                <tr
                  v-for="entry in entries"
                  :key="entry.id"
                  data-testid="entry-row"
                  class="hover:bg-slate-50 dark:hover:bg-slate-800/40"
                >
                  <td class="px-4 py-2.5">
                    <span class="text-xs font-mono px-2 py-0.5 rounded bg-slate-100 dark:bg-slate-800">
                      {{ entryBadge(entry) }}
                    </span>
                  </td>
                  <td class="px-4 py-2.5 font-mono text-xs max-w-xl truncate">
                    {{ entrySummary(entry) }}
                  </td>
                  <td class="px-4 py-2.5 text-xs text-slate-500 whitespace-nowrap">
                    {{ entry.created_at }}
                  </td>
                  <td class="px-4 py-2.5 text-right">
                    <Link
                      :href="`${basePath}/${screen}/${entry.id}`"
                      data-testid="entry-view-link"
                      class="text-xs font-medium text-indigo-600 dark:text-indigo-400 hover:underline"
                    >
                      View
                    </Link>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>

          <div v-if="hasMore && entries.length > 0" class="text-center">
            <button
              type="button"
              class="px-4 py-2 text-sm rounded bg-white dark:bg-slate-900 border border-slate-300 dark:border-slate-700 hover:bg-slate-50"
              @click="loadEntries(entries[entries.length - 1].sequence)"
            >
              Load Older Entries
            </button>
          </div>
        </section>
      </main>
    </div>
  </div>
</template>

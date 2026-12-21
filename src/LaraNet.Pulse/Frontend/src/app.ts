import { createApp, h, type DefineComponent } from 'vue';
import { createInertiaApp } from '@inertiajs/vue3';
import './app.css';
import Dashboard from './Dashboard.vue';

const pages: Record<string, DefineComponent> = {
  'Pulse/Dashboard': Dashboard as unknown as DefineComponent,
};

createInertiaApp({
  resolve: (name) => {
    const page = pages[name];
    if (!page) {
      throw new Error(`Unknown Pulse Inertia page: ${name}`);
    }
    return page;
  },
  setup({ el, App, props, plugin }) {
    createApp({ render: () => h(App, props) })
      .use(plugin)
      .mount(el);
  },
});

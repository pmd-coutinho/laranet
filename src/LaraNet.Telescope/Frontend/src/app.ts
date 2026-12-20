import { createApp, h, type DefineComponent } from 'vue';
import { createInertiaApp } from '@inertiajs/vue3';
import './app.css';
import Dashboard from './Pages/Telescope/Dashboard.vue';

const pages: Record<string, DefineComponent> = {
  'Telescope/Dashboard': Dashboard as unknown as DefineComponent,
};

createInertiaApp({
  resolve: (name) => {
    const page = pages[name];
    if (!page) {
      throw new Error(`Unknown Telescope Inertia page: ${name}`);
    }
    return page;
  },
  setup({ el, App, props, plugin }) {
    createApp({ render: () => h(App, props) })
      .use(plugin)
      .mount(el);
  },
});

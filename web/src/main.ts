import { createApp } from 'vue'
import { createPinia } from 'pinia'
import { Dialog, Notify, Quasar } from 'quasar'

import 'quasar/dist/quasar.css'
import './styles.css'

import App from './App.vue'
import { i18n } from './i18n'
import { materialIconSet } from './lib/icon-set'
import { startRouter } from './router'
import { useUiStore } from './stores/ui'

const app = createApp(App)

app.use(createPinia())
app.use(i18n)
app.use(Quasar, {
  plugins: { Dialog, Notify },
  iconSet: materialIconSet,
  config: {
    notify: { position: 'top-right', timeout: 3200 },
  },
})

const ui = useUiStore()
ui.applyTheme()
ui.applyLocale()
startRouter()

app.mount('#app')

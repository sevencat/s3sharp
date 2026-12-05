<script setup lang="ts">
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { QBtn, QInput } from 'quasar'

import AppIcon from '@/components/AppIcon.vue'
import { ApiError } from '@/lib/api'
import { useSessionStore } from '@/stores/session'
import { useUiStore } from '@/stores/ui'

const { t } = useI18n()
const session = useSessionStore()
const ui = useUiStore()

const userName = ref('')
const password = ref('')
const reveal = ref(false)
const busy = ref(false)
const error = ref('')

function explain(cause: unknown): string {
  if (cause instanceof ApiError) {
    if (cause.code === 'invalid_credentials') {
      return t('login.invalid')
    }
    if (cause.code === 'too_many_requests') {
      return t('login.locked')
    }
    if (cause.code === 'console_not_configured') {
      return t('login.notConfigured')
    }
    return t('login.failed', { message: cause.message || cause.code })
  }
  return t('login.failed', { message: cause instanceof Error ? cause.message : String(cause) })
}

async function submit(): Promise<void> {
  if (busy.value) {
    return
  }
  if (!userName.value.trim() || !password.value) {
    error.value = t('login.required')
    return
  }

  busy.value = true
  error.value = ''
  try {
    await session.signIn(userName.value.trim(), password.value)
    password.value = ''
  } catch (cause) {
    error.value = explain(cause)
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div class="login">
    <section class="login__aside">
      <div class="login__brand">
        <div class="login__mark">S3</div>
        <div class="login__brand-text">
          <strong>{{ t('brand.name') }}</strong>
          <span>{{ t('brand.product') }}</span>
        </div>
      </div>

      <div class="login__pitch">
        <p class="login__eyebrow">{{ t('login.eyebrow') }}</p>
        <h1>{{ t('login.subtitle') }}</h1>
        <ul class="login__highlights">
          <li>
            <AppIcon name="check" :size="15" />
            {{ t('login.highlight1') }}
          </li>
          <li>
            <AppIcon name="check" :size="15" />
            {{ t('login.highlight2') }}
          </li>
          <li>
            <AppIcon name="check" :size="15" />
            {{ t('login.highlight3') }}
          </li>
        </ul>
      </div>

      <p class="login__footer">{{ t('login.footer') }}</p>
    </section>

    <section class="login__panel">
      <div class="login__panel-top">
        <button
          type="button"
          class="icon-btn"
          :title="t('shell.theme')"
          :aria-label="t('shell.theme')"
          @click="ui.toggleTheme()"
        >
          <AppIcon :name="ui.isDark ? 'sun' : 'moon'" :size="18" />
        </button>
        <button
          type="button"
          class="icon-btn"
          :aria-label="t('shell.language')"
          @click="ui.toggleLocale()"
        >
          <span class="lang-toggle">{{ ui.locale === 'zh-CN' ? '中' : 'EN' }}</span>
        </button>
      </div>

      <form class="login__card" @submit.prevent="submit">
        <div class="login__card-head">
          <p class="login__eyebrow">{{ t('login.eyebrow') }}</p>
          <h2>{{ t('login.title') }}</h2>
          <p>{{ t('login.subtitle') }}</p>
        </div>

        <label class="field">
          <span class="field__label">{{ t('login.user') }}</span>
          <QInput
            v-model="userName"
            outlined
            dense
            autofocus
            autocomplete="username"
            :placeholder="t('login.userPlaceholder')"
            :disable="busy"
            @keyup.enter="submit"
          />
        </label>

        <label class="field">
          <span class="field__label">{{ t('login.password') }}</span>
          <QInput
            v-model="password"
            outlined
            dense
            :type="reveal ? 'text' : 'password'"
            autocomplete="current-password"
            :placeholder="t('login.passwordPlaceholder')"
            :disable="busy"
            @keyup.enter="submit"
          >
            <template #append>
              <button
                type="button"
                class="field__reveal"
                :aria-label="t('login.password')"
                @click="reveal = !reveal"
              >
                <AppIcon :name="reveal ? 'eyeOff' : 'eye'" :size="16" />
              </button>
            </template>
          </QInput>
        </label>

        <p v-if="error" class="login__error" role="alert">{{ error }}</p>

        <QBtn
          type="submit"
          class="login__submit"
          color="primary"
          text-color="dark"
          no-caps
          unelevated
          :loading="busy"
          :label="busy ? t('login.submitting') : t('login.submit')"
        />
      </form>
    </section>
  </div>
</template>

<style scoped>
.login {
  min-height: 100vh;
  display: grid;
  grid-template-columns: minmax(0, 1.05fr) minmax(0, 1fr);
  background: var(--s3-bg);
}

.login__aside {
  position: relative;
  display: flex;
  flex-direction: column;
  padding: 40px 48px;
  overflow: hidden;
  background:
    radial-gradient(1100px 520px at -10% -20%, var(--s3-primary-soft), transparent 60%),
    radial-gradient(700px 420px at 110% 110%, var(--s3-primary-soft), transparent 65%),
    var(--s3-sidebar);
  border-right: 1px solid var(--s3-border);
}

.login__aside::after {
  content: '';
  position: absolute;
  inset: 0;
  background-image: linear-gradient(var(--s3-border) 1px, transparent 1px),
    linear-gradient(90deg, var(--s3-border) 1px, transparent 1px);
  background-size: 44px 44px;
  opacity: 0.35;
  mask-image: radial-gradient(circle at 30% 40%, black, transparent 78%);
  pointer-events: none;
}

.login__brand {
  position: relative;
  z-index: 1;
  display: flex;
  align-items: center;
  gap: 11px;
}

.login__mark {
  display: grid;
  place-items: center;
  width: 38px;
  height: 38px;
  border-radius: 11px;
  background: linear-gradient(150deg, var(--s3-primary), var(--s3-primary-strong));
  color: #04120f;
  font-size: 13px;
  font-weight: 750;
}

.login__brand-text {
  display: flex;
  flex-direction: column;
}

.login__brand-text strong {
  font-size: 15px;
  color: var(--s3-text);
}

.login__brand-text span {
  font-size: 11.5px;
  color: var(--s3-muted);
}

.login__pitch {
  position: relative;
  z-index: 1;
  margin: auto 0;
  max-width: 460px;
}

.login__eyebrow {
  margin: 0 0 12px;
  font-size: 11px;
  font-weight: 650;
  letter-spacing: 0.12em;
  text-transform: uppercase;
  color: var(--s3-primary);
}

.login__pitch h1 {
  margin: 0 0 26px;
  font-size: clamp(26px, 3vw, 36px);
  line-height: 1.18;
  letter-spacing: -0.025em;
  font-weight: 640;
  color: var(--s3-text);
}

.login__highlights {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 13px;
}

.login__highlights li {
  display: flex;
  align-items: center;
  gap: 10px;
  font-size: 13.5px;
  color: var(--s3-muted-strong);
}

.login__highlights :deep(.app-icon) {
  color: var(--s3-primary);
}

.login__footer {
  position: relative;
  z-index: 1;
  margin: 0;
  font-size: 11.5px;
  color: var(--s3-muted);
}

.login__panel {
  position: relative;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 40px 32px;
}

.login__panel-top {
  position: absolute;
  top: 20px;
  right: 22px;
  display: flex;
  gap: 4px;
}

.login__card {
  width: min(380px, 100%);
  display: flex;
  flex-direction: column;
  gap: 16px;
}

.login__card-head {
  margin-bottom: 8px;
}

.login__card-head h2 {
  margin: 0 0 8px;
  font-size: 25px;
  font-weight: 650;
  letter-spacing: -0.02em;
  color: var(--s3-text);
}

.login__card-head p {
  margin: 0;
  font-size: 13.5px;
  line-height: 1.55;
  color: var(--s3-muted);
}

.login__card-head .login__eyebrow {
  margin-bottom: 8px;
}

.field {
  display: flex;
  flex-direction: column;
  gap: 7px;
}

.field__label {
  font-size: 12.5px;
  font-weight: 550;
  color: var(--s3-muted-strong);
}

.field__reveal {
  display: grid;
  place-items: center;
  border: none;
  background: transparent;
  color: var(--s3-muted);
  cursor: pointer;
  padding: 2px;
}

.field__reveal:hover {
  color: var(--s3-text);
}

.login__error {
  margin: 0;
  padding: 10px 12px;
  border-radius: 9px;
  font-size: 12.5px;
  line-height: 1.5;
  color: var(--s3-danger);
  background: var(--s3-danger-soft);
  border: 1px solid var(--s3-danger-border);
}

.login__submit {
  width: 100%;
  height: 42px;
  border-radius: 10px;
  font-weight: 600;
  letter-spacing: 0.01em;
}

.icon-btn {
  display: grid;
  place-items: center;
  width: 34px;
  height: 34px;
  border: 1px solid transparent;
  border-radius: 9px;
  background: transparent;
  color: var(--s3-muted-strong);
  cursor: pointer;
}

.icon-btn:hover {
  background: var(--s3-hover);
  color: var(--s3-text);
}

.lang-toggle {
  font-size: 11.5px;
  font-weight: 650;
}

@media (max-width: 900px) {
  .login {
    grid-template-columns: minmax(0, 1fr);
  }

  .login__aside {
    display: none;
  }
}
</style>

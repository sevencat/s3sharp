<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'

import AppIcon from '@/components/AppIcon.vue'
import PageHeader from '@/components/PageHeader.vue'
import { api, type SettingsReport } from '@/lib/api'
import { useErrorText } from '@/lib/errors'
import { formatDateTime } from '@/lib/format'

const { t } = useI18n()
const errorText = useErrorText()

const report = ref<SettingsReport | null>(null)
const loading = ref(true)
const error = ref('')

async function load(): Promise<void> {
  loading.value = true
  error.value = ''
  try {
    report.value = await api.settingsReport()
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    loading.value = false
  }
}

onMounted(load)
</script>

<template>
  <PageHeader :title="t('pages.settings.title')" :subtitle="t('pages.settings.subtitle')">
    <template #actions>
      <button type="button" class="btn btn--ghost" :disabled="loading" @click="load">
        <AppIcon name="refresh" :size="16" />
        {{ t('common.refresh') }}
      </button>
    </template>
  </PageHeader>

  <div v-if="error" class="error-banner" role="alert">
    <AppIcon name="warning" :size="16" />
    <span>{{ error }}</span>
    <button type="button" class="btn btn--sm btn--ghost" @click="load">
      {{ t('common.retry') }}
    </button>
  </div>

  <div v-if="loading && !report" class="state-box">{{ t('common.loading') }}</div>

  <template v-else-if="report">
    <div class="read-only-banner">
      <AppIcon name="lock" :size="17" />
      <div>
        <strong>{{ t('settings.readOnlyTitle') }}</strong>
        <p>{{ t('settings.readOnlyBody') }}</p>
      </div>
    </div>

    <div class="meta-strip">
      <span>{{ t('settings.version') }} <strong>{{ report.version }}</strong></span>
      <span>{{ t('settings.generated') }} <strong>{{ formatDateTime(report.generatedAt) }}</strong></span>
    </div>

    <div class="settings-grid">
      <section class="panel">
        <div class="panel__head">
          <h2>{{ t('settings.adminUiTitle') }}</h2>
        </div>
        <dl class="panel__body settings-list">
          <div class="settings-row">
            <dt>{{ t('settings.path') }}</dt>
            <dd>
              <code class="settings-path">{{ report.adminUi.path }}</code>
              <span class="settings-note">{{ t('settings.adminUiPathHint') }}</span>
            </dd>
          </div>
          <div class="settings-row">
            <dt>{{ t('settings.embedded') }}</dt>
            <dd>{{ report.adminUi.embedded ? t('common.yes') : t('common.no') }}</dd>
          </div>
        </dl>
      </section>

      <section class="panel">
        <div class="panel__head">
          <h2>{{ t('settings.consoleTitle') }}</h2>
        </div>
        <dl class="panel__body settings-list">
          <div class="settings-row">
            <dt>{{ t('settings.path') }}</dt>
            <dd>
              <code class="settings-path">{{ report.console.path }}</code>
              <span class="settings-note">{{ t('settings.consolePathHint') }}</span>
            </dd>
          </div>
          <div class="settings-row">
            <dt>{{ t('settings.sessionHours') }}</dt>
            <dd>{{ t('settings.hours', report.console.sessionHours) }}</dd>
          </div>
          <div class="settings-row">
            <dt>{{ t('settings.loginMaxAttempts') }}</dt>
            <dd>{{ report.console.loginMaxAttempts }}</dd>
          </div>
          <div class="settings-row">
            <dt>{{ t('settings.loginLockout') }}</dt>
            <dd>{{ t('settings.seconds', report.console.loginLockoutSeconds) }}</dd>
          </div>
          <div class="settings-row">
            <dt>{{ t('settings.publicOrigin') }}</dt>
            <dd>{{ report.console.publicOrigin || t('settings.notSet') }}</dd>
          </div>
        </dl>
      </section>

      <section class="panel settings-prefixes">
        <div class="panel__head">
          <h2>{{ t('settings.prefixesTitle') }}</h2>
        </div>
        <div class="panel__body">
          <p v-if="report.reservedPathPrefixes.length === 0" class="settings-note settings-note--block">
            {{ t('settings.prefixesEmpty') }}
          </p>
          <template v-else>
            <div class="prefix-list">
              <code v-for="prefix in report.reservedPathPrefixes" :key="prefix" class="prefix-chip">
                {{ prefix }}
              </code>
            </div>
            <p class="settings-note settings-note--block">{{ t('settings.prefixesHint') }}</p>
          </template>
        </div>
      </section>
    </div>
  </template>
</template>

<style scoped>
.read-only-banner {
  display: flex;
  align-items: flex-start;
  gap: 11px;
  padding: 13px 16px;
  margin-bottom: 14px;
  border: 1px solid var(--s3-border-strong);
  border-radius: 10px;
  background: var(--s3-panel-2);
  color: var(--s3-muted-strong);
}

.read-only-banner strong {
  display: block;
  color: var(--s3-text);
  font-size: 13.5px;
  font-weight: 600;
}

.read-only-banner p {
  margin: 3px 0 0;
  font-size: 12.5px;
  max-width: 90ch;
}

.meta-strip {
  display: flex;
  gap: 22px;
  flex-wrap: wrap;
  margin-bottom: 18px;
  color: var(--s3-muted);
  font-size: 12.5px;
}

.meta-strip strong {
  color: var(--s3-text);
  font-weight: 550;
  font-variant-numeric: tabular-nums;
}

.settings-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(320px, 1fr));
  gap: 14px;
  align-items: start;
}

.settings-prefixes {
  grid-column: 1 / -1;
}

.settings-list {
  display: grid;
  gap: 12px;
  margin: 0;
}

.settings-row {
  display: flex;
  align-items: baseline;
  justify-content: space-between;
  gap: 18px;
  font-size: 13px;
}

.settings-row dt {
  color: var(--s3-muted);
  flex: none;
}

.settings-row dd {
  margin: 0;
  text-align: right;
  min-width: 0;
}

.settings-path {
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12.5px;
  word-break: break-all;
}

.settings-note {
  display: block;
  margin-top: 3px;
  color: var(--s3-muted);
  font-size: 12px;
  font-weight: 400;
}

.settings-note--block {
  margin: 0;
}

.prefix-list {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}

.prefix-chip {
  padding: 3px 9px;
  border: 1px solid var(--s3-border-strong);
  border-radius: 7px;
  background: var(--s3-panel-2);
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12px;
}
</style>

<script setup lang="ts">
import { useI18n } from 'vue-i18n'

import AppIcon from './AppIcon.vue'
import { navigate } from '@/router'

withDefaults(
  defineProps<{
    title: string
    subtitle?: string
    icon?: string
  }>(),
  { icon: 'info' },
)

const { t } = useI18n()
</script>

<template>
  <div class="placeholder">
    <div class="placeholder__icon">
      <AppIcon :name="icon" :size="26" />
    </div>
    <h2>{{ title }}</h2>
    <p v-if="subtitle">{{ subtitle }}</p>
    <p class="placeholder__body">{{ t('placeholder.body') }}</p>
    <button type="button" class="btn btn--ghost" @click="navigate({ name: 'dashboard' })">
      {{ t('placeholder.back') }}
    </button>
  </div>
</template>

<style scoped>
.placeholder {
  display: flex;
  flex-direction: column;
  align-items: center;
  text-align: center;
  gap: 10px;
  padding: 64px 24px;
  border: 1px dashed var(--s3-border-strong);
  border-radius: var(--s3-radius);
  background: var(--s3-panel);
}

.placeholder__icon {
  display: grid;
  place-items: center;
  width: 52px;
  height: 52px;
  border-radius: 14px;
  background: var(--s3-primary-soft);
  color: var(--s3-primary);
  margin-bottom: 6px;
}

.placeholder h2 {
  margin: 0;
  font-size: 17px;
  font-weight: 620;
  color: var(--s3-text);
}

.placeholder p {
  margin: 0;
  font-size: 13.5px;
  color: var(--s3-muted);
  max-width: 460px;
}

.placeholder__body {
  color: var(--s3-muted);
}

.placeholder .btn {
  margin-top: 10px;
}
</style>

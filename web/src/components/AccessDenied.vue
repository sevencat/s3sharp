<script setup lang="ts">
import { useI18n } from 'vue-i18n'

import AppIcon from './AppIcon.vue'
import { navigate } from '@/router'

defineProps<{
  role: string
}>()

const { t } = useI18n()
</script>

<template>
  <div class="denied">
    <div class="denied__icon">
      <AppIcon name="lock" :size="26" />
    </div>
    <h2>{{ t('accessDenied.title') }}</h2>
    <p>{{ t('accessDenied.description', { role }) }}</p>
    <button type="button" class="btn btn--ghost" @click="navigate({ name: 'dashboard' })">
      {{ t('accessDenied.back') }}
    </button>
  </div>
</template>

<style scoped>
.denied {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 10px;
  padding: 68px 24px;
  text-align: center;
  border: 1px solid var(--s3-border);
  border-radius: var(--s3-radius);
  background: var(--s3-panel);
}

.denied__icon {
  display: grid;
  place-items: center;
  width: 52px;
  height: 52px;
  border-radius: 14px;
  background: var(--s3-danger-soft);
  color: var(--s3-danger);
}

.denied h2 {
  margin: 6px 0 0;
  font-size: 17px;
  color: var(--s3-text);
}

.denied p {
  margin: 0;
  font-size: 13.5px;
  color: var(--s3-muted);
}
</style>

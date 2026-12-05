<script setup lang="ts">
import AppIcon from './AppIcon.vue'

withDefaults(
  defineProps<{
    label: string
    value: string
    hint?: string
    icon?: string
    tone?: 'default' | 'accent' | 'warning' | 'danger'
  }>(),
  { tone: 'default' },
)
</script>

<template>
  <div class="stat-card" :class="`stat-card--${tone}`">
    <div class="stat-card__head">
      <span class="stat-card__label">{{ label }}</span>
      <AppIcon v-if="icon" :name="icon" :size="17" class="stat-card__icon" />
    </div>
    <div class="stat-card__value">{{ value }}</div>
    <div v-if="hint" class="stat-card__hint">{{ hint }}</div>
  </div>
</template>

<style scoped>
.stat-card {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 18px 18px 16px;
  border: 1px solid var(--s3-border);
  border-radius: var(--s3-radius);
  background: var(--s3-panel);
  min-height: 108px;
}

.stat-card__head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
}

.stat-card__label {
  font-size: 12.5px;
  font-weight: 550;
  letter-spacing: 0.02em;
  text-transform: uppercase;
  color: var(--s3-muted);
}

.stat-card__icon {
  color: var(--s3-muted);
}

.stat-card__value {
  font-size: 26px;
  font-weight: 650;
  letter-spacing: -0.02em;
  font-variant-numeric: tabular-nums;
  color: var(--s3-text);
}

.stat-card__hint {
  font-size: 12.5px;
  color: var(--s3-muted);
}

.stat-card--accent .stat-card__value {
  color: var(--s3-primary);
}

.stat-card--warning .stat-card__value {
  color: var(--s3-warning);
}

.stat-card--danger .stat-card__value {
  color: var(--s3-danger);
}
</style>

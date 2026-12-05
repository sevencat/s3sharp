<script setup lang="ts">
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'

import PageHeader from '@/components/PageHeader.vue'
import PagePlaceholder from '@/components/PagePlaceholder.vue'

const props = defineProps<{
  page: string
  icon: string
  titleOverride?: string
}>()

const { t } = useI18n()

const title = computed(() => props.titleOverride ?? t(`pages.${props.page}.title`))
const subtitle = computed(() => t(`pages.${props.page}.subtitle`))
</script>

<template>
  <PageHeader :title="title" :subtitle="subtitle" />
  <PagePlaceholder :title="title" :subtitle="subtitle" :icon="icon" />
</template>

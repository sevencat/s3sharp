<script setup lang="ts">
const props = withDefaults(
  defineProps<{
    name: string
    size?: number
    strokeWidth?: number
  }>(),
  { size: 18, strokeWidth: 1.7 },
)

const paths: Record<string, string[]> = {
  dashboard: ['M3.5 3.5h7v7h-7z', 'M13.5 3.5h7v7h-7z', 'M3.5 13.5h7v7h-7z', 'M13.5 13.5h7v7h-7z'],
  bucket: [
    'M4 7.5c0-1.9 3.6-3.5 8-3.5s8 1.6 8 3.5-3.6 3.5-8 3.5-8-1.6-8-3.5z',
    'M4 7.5v9c0 1.9 3.6 3.5 8 3.5s8-1.6 8-3.5v-9',
  ],
  server: ['M3.5 4.5h17v6h-17z', 'M3.5 13.5h17v6h-17z', 'M7 7.5h.01', 'M7 16.5h.01'],
  pulse: ['M3 12h3.5l2.5-7 4 14 2.5-7H21'],
  key: ['M20.5 8.5a5 5 0 1 1-10 0 5 5 0 0 1 10 0z', 'M11.2 11.8 3 20', 'M6 17l2 2', 'M3 20l1.5 1.5'],
  shield: ['M12 21s7.5-3.6 7.5-9.5V5.6L12 3 4.5 5.6v5.9C4.5 17.4 12 21 12 21z', 'M9 12l2 2 4-4'],
  users: [
    'M9 11a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7z',
    'M2.5 20c0-3.6 2.9-5.5 6.5-5.5s6.5 1.9 6.5 5.5',
    'M16 4.6a3.5 3.5 0 0 1 0 6.8',
    'M17.5 14.8c2.4.6 4 2.3 4 5.2',
  ],
  audit: ['M6 3.5h9l4 4v13H6z', 'M15 3.5v4h4', 'M9 12h7', 'M9 15.5h7', 'M9 8.5h2'],
  settings: [
    'M4 6.5h16',
    'M4 12h16',
    'M4 17.5h16',
    'M8.5 4.5v4',
    'M15.5 10v4',
    'M10.5 15.5v4',
  ],
  logout: ['M10 20H5.5A1.5 1.5 0 0 1 4 18.5v-13A1.5 1.5 0 0 1 5.5 4H10', 'M15 8l4 4-4 4', 'M19 12H9'],
  menu: ['M3.5 6.5h17', 'M3.5 12h17', 'M3.5 17.5h17'],
  close: ['M6 6l12 12', 'M18 6L6 18'],
  plus: ['M12 5v14', 'M5 12h14'],
  refresh: ['M20 11a8 8 0 1 0-2.4 5.7', 'M20 4.5V11h-6'],
  upload: ['M12 16V4.5', 'M7 9.5l5-5 5 5', 'M4.5 19.5h15'],
  download: ['M12 4.5V16', 'M7 11l5 5 5-5', 'M4.5 19.5h15'],
  trash: ['M4 7h16', 'M9.5 7V4.5h5V7', 'M6.5 7l1 13h9l1-13', 'M10 11v5.5', 'M14 11v5.5'],
  search: ['M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14z', 'M20.5 20.5 16.5 16.5'],
  external: ['M14 4.5h5.5V10', 'M19.5 4.5 11 13', 'M19.5 14.5v5H4.5v-15h5'],
  chevronRight: ['M9 5l7 7-7 7'],
  arrowLeft: ['M19 12H5', 'M11 6l-6 6 6 6'],
  chevronDown: ['M5 9l7 7 7-7'],
  folder: ['M3.5 6.5h6l2 2h9v10h-17z'],
  file: ['M6.5 3.5h8l4 4v13h-12z', 'M14.5 3.5v4h4'],
  user: ['M12 12a4 4 0 1 0 0-8 4 4 0 0 0 0 8z', 'M4.5 20.5c0-4 3.4-6 7.5-6s7.5 2 7.5 6'],
  info: ['M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18z', 'M12 11v6', 'M12 7.5h.01'],
  warning: ['M12 3 2.5 20.5h19z', 'M12 9v5', 'M12 17.5h.01'],
  lock: ['M6.5 10.5h11v9h-11z', 'M8.5 10.5V7.5a3.5 3.5 0 0 1 7 0v3'],
  check: ['M5 12.5l4.5 4.5L19 7.5'],
  copy: ['M8.5 8.5h11v11h-11z', 'M15.5 8.5v-4h-11v11h4'],
  eye: ['M2.5 12S6 6.5 12 6.5 21.5 12 21.5 12 18 17.5 12 17.5 2.5 12 2.5 12z', 'M12 9.5a2.5 2.5 0 1 0 0 5 2.5 2.5 0 0 0 0-5z'],
  eyeOff: [
    'M4 4l16 16',
    'M9.9 5.1A10.6 10.6 0 0 1 12 5c6 0 9.5 7 9.5 7a17 17 0 0 1-3.3 4.1',
    'M6.4 6.9C3.9 8.6 2.5 12 2.5 12S6 19 12 19a10 10 0 0 0 4.4-1',
    'M10.2 10.4a2.5 2.5 0 0 0 3.4 3.4',
  ],
  sun: [
    'M12 8a4 4 0 1 0 0 8 4 4 0 0 0 0-8z',
    'M12 2.5v2',
    'M12 19.5v2',
    'M2.5 12h2',
    'M19.5 12h2',
    'M5.2 5.2l1.4 1.4',
    'M17.4 17.4l1.4 1.4',
    'M18.8 5.2l-1.4 1.4',
    'M6.6 17.4l-1.4 1.4',
  ],
  moon: ['M20.5 14.5A8.5 8.5 0 0 1 9.5 3.5a8.5 8.5 0 1 0 11 11z'],
  dot: ['M12 12h.01'],
}

const shape = (): string[] => paths[props.name] ?? paths.dot
</script>

<template>
  <svg
    class="app-icon"
    :width="size"
    :height="size"
    viewBox="0 0 24 24"
    fill="none"
    stroke="currentColor"
    :stroke-width="strokeWidth"
    stroke-linecap="round"
    stroke-linejoin="round"
    aria-hidden="true"
  >
    <path v-for="(d, index) in shape()" :key="index" :d="d" />
  </svg>
</template>

<style scoped>
.app-icon {
  flex: none;
  display: block;
}
</style>

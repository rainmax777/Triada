import { api } from './api.js';

export const state = {
  user: null,
  meta: null
};

export async function loadMeta() {
  state.meta = await api.get('/api/meta');
  return state.meta;
}

export function setting(key, fallback = '') {
  return state.meta?.settings?.[key] ?? fallback;
}

export const isDeveloper = () => !!state.user?.isDeveloper;
export const isReadOnly = () => isDeveloper();
export const isOwner = () => state.user?.role === 'owner';
export const isAdmin = () => state.user?.role === 'admin';
export const canManage = () => isDeveloper() || isOwner() || isAdmin();
export const isTrainer = () => state.user?.role === 'trainer';
export const isStudent = () => state.user?.role === 'student';
export const isParent = () => state.user?.role === 'parent';

export function trainerOptions() {
  return (state.meta?.trainers || []).map((t) => ({ value: t.id, label: t.full_name }));
}

export function groupOptions(onlyActive = true) {
  return (state.meta?.groups || [])
    .filter((g) => !onlyActive || g.active)
    .map((g) => ({ value: g.id, label: g.name }));
}

export function studentOptions() {
  return (state.meta?.students || [])
    .filter((s) => s.active)
    .map((s) => ({ value: s.id, label: `${s.full_name}${s.phone ? ' · ' + s.phone : ''}` }));
}

export function parentOptions() {
  return (state.meta?.parents || []).map((p) => ({ value: p.id, label: p.full_name }));
}

export function tariffOptions() {
  return (state.meta?.tariffs || [])
    .filter((t) => t.active)
    .map((t) => ({ value: t.id, label: `${t.name} · ${Number(t.price) ? Number(t.price).toLocaleString('ru-RU') + ' ₽' : 'бесплатно'}` }));
}

export function locationOptions() {
  return (state.meta?.locations || []).filter((l) => l.active).map((l) => ({ value: l.id, label: l.name }));
}

export function directionOptions() {
  return (state.meta?.directions || []).filter((d) => d.active).map((d) => ({ value: d.id, label: d.name }));
}

export function findMeta(list, id) {
  return (state.meta?.[list] || []).find((x) => Number(x.id) === Number(id));
}

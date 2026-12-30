import { describe, expect, it, vi } from 'vitest';
import { safeResponse, unavailable } from './api.js';
import { knowledgePage, mountKnowledgePage, renderKnowledge } from './page.js';
import { matchRoute } from '../../app/routes.js';

describe('knowledge catalogue', () => {
  it('escapes procedure content and keeps reported results distinct', () => {
    const payload = { ...unavailable(), status: 'available', sourceId: 'secret-source', profileKey: 'secret-profile',
      applications: { ReportedSuccess: 2, VerifiedSuccess: 1 }, feedback: { Helpful: 3 },
      procedures: [{ goal: '<img src=x onerror=alert(1)>', revision: 2, steps: '<script>alert(2)</script>',
        applicability: 'local', preconditions: 'ready', verification: 'check' }] };
    const projected = safeResponse(payload);
    expect(JSON.stringify(projected)).not.toContain('secret-source');
    expect(JSON.stringify(projected)).not.toContain('secret-profile');
    document.body.innerHTML = renderKnowledge(projected);
    expect(document.querySelector('script')).toBeNull();
    expect(document.querySelector('img')).toBeNull();
    expect(document.body.textContent).toContain('<script>alert(2)</script>');
    expect(document.body.textContent).toContain('Успех со слов агента: 2');
    expect(document.body.textContent).toContain('их независимость не подтверждена');
    expect(document.querySelector('button, form, input')).toBeNull();
  });

  it('bounds rows, allows only known counters and clamps malformed numbers', () => {
    const payload = { ...unavailable(), status: 'available', classifiedCount: -10, procedureCount: Infinity,
      procedures: Array.from({ length: 60 }, () => ({ goal: 'x'.repeat(2000), revision: 1 })),
      feedback: { Helpful: 2, secretSource: 99 }, reviewReasons: { unknown: 30 } };
    const state = safeResponse(payload);
    expect(state.procedures).toHaveLength(50);
    expect(state.procedures[0].goal).toHaveLength(1000);
    expect(state.feedback).toEqual({ Helpful: 2 });
    expect(state.reviewReasons).toEqual({});
    expect(state.classifiedCount).toBe(0);
    expect(state.procedureCount).toBe(0);
  });

  it('has explicit unavailable and unknown-route states', () => {
    expect(renderKnowledge(safeResponse(null))).toContain('Каталог знаний недоступен');
    expect(matchRoute('/knowledge').name).toBe('knowledge');
    expect(matchRoute('/knowledge/unknown').name).toBe('not-found');
  });

  it('filters current-source cards and distinguishes an unknown rating from zero', () => {
    const state = safeResponse({ ...unavailable(), status: 'available', sources: [
      { class: 'L11', preview: 'knowledge preview', sourceRevision: 1, windows: [{ days: 1, utility: null, ratingSampleSize: 0 }] },
      { class: 'L12', preview: 'procedure preview', sourceRevision: 2, windows: [{ days: 7, utility: 0, ratingSampleSize: 3 }] }
    ] });
    document.body.innerHTML = renderKnowledge(state, 'L11');
    expect(document.body.textContent).toContain('knowledge preview');
    const dispose = mountKnowledgePage(document.body);
    expect(document.querySelector('[data-knowledge-item="L12"]')?.hasAttribute('hidden')).toBe(true);
    dispose?.();
    expect(document.body.textContent).toContain('Полезность неизвестна');
    document.body.innerHTML = renderKnowledge(state, 'L12');
    expect(document.body.textContent).toContain('Полезность 0%');
    expect(document.body.textContent).toContain('Оценок 3');
  });
});


it('explains empty classifications separately from saved memory and names human-readable classes', () => {
  document.body.innerHTML = renderKnowledge({...unavailable(),status:'available'});
  expect(document.querySelector('.memory-layers summary')?.textContent).toContain('уровни памяти');
  expect(document.querySelector('a[href="/memory-reader"]')).not.toBeNull();
  expect(document.body.textContent).toContain('Ноль здесь не означает');
  const dispose = mountKnowledgePage(document.body);
  expect(document.body.textContent).toContain('Процедуры · L12');
  dispose?.();
  expect(document.body.textContent).toContain('L1 · Личный контекст агента');
});


it('unavailable knowledge offers a read-only retry preserving the class and a real status link',()=>{
  document.body.innerHTML=renderKnowledge(unavailable(),'L12');
  const retry=document.querySelector<HTMLAnchorElement>('a.ui-button')!;
  expect(retry.getAttribute('href')).toBe('/knowledge?class=L12');
  expect(document.querySelector('a[href="/memory-status"]')).not.toBeNull();
  expect(document.body.textContent).not.toContain('Нет доступных текущих записей');
  expect(document.querySelector('form')).toBeNull();
});

it('keeps final-page navigation visible and renders only allowlisted usage fields', () => {
  const state = safeResponse({ ...unavailable(), status: 'available', offset: 50, limit: 50,
    usage: { storedMetadata: 52, currentMetadata: 51, pendingClassifications: 1, requestKey: 'secret-id',
      lastClassificationUtc: '<img src=x>', namespaceRequests: 130, maximumRequests: 1000, estimatedDaysToRequestLimit: 8 },
    taskWorkingCapacity: { active: 3, maximumActive: 128, retained: 1500, maximumRetained: 1000000 },
    sources: [{ class: 'L13', preview: 'last', sourceRevision: 2, windows: [{ days: 0, presented: 18 }] }],
  });
  document.body.innerHTML = renderKnowledge(state, 'L11');
  const dispose = mountKnowledgePage(document.body);
  expect(document.querySelector<HTMLAnchorElement>('[data-knowledge-page="1"]')?.getAttribute('href')).toBe('/knowledge?class=L11');
  expect(document.querySelector('[data-knowledge-page="3"]')).toBeNull();
  expect(document.body.textContent).toContain('Страница 2 из 2');
  expect(document.body.textContent).toContain('Меток сохранено 52, актуальны 51');
  expect(document.body.textContent).toContain('около 8 дн.');
  expect(document.body.textContent).toContain('активны 3 из 128');
  expect(document.body.textContent).toContain('За всё время · показано 18');
  expect(JSON.stringify(state)).not.toContain('secret-id');
  expect(document.querySelector('img')).toBeNull();
  dispose?.();
});

it('preserves the requested page and class on retry and offers direct navigation to the end', () => {
  document.body.innerHTML = renderKnowledge({ ...unavailable(), offset: 100 }, 'L13');
  expect(document.querySelector('a.ui-button')?.getAttribute('href')).toBe('/knowledge?class=L13&page=3');
  document.body.innerHTML = renderKnowledge(safeResponse({ ...unavailable(), status: 'available', hasMore: true,
    usage: { storedMetadata: 205, currentMetadata: 201 } }), 'L13');
  expect(document.querySelector('[data-knowledge-page="2"]')?.getAttribute('href')).toBe('/knowledge?class=L13&page=2');
  expect(document.querySelector('[data-knowledge-page="5"]')?.getAttribute('href')).toBe('/knowledge?class=L13&page=5');
});

it('shows an exhausted quota even when there was no recent traffic and validates profile dates', () => {
  const state = safeResponse({ ...unavailable(), status: 'available',
    usage: { maximumRequests: 8, namespaceRequests: 8, requestsLast7Days: 0, estimatedDaysToRequestLimit: null,
      lastMutationUtc: '2026-03-01T10:30:00Z', lastClassificationUtc: '2026-02-02T09:20:00Z', lastDeferredUtc: '<img src=x>' },
    taskWorkingCapacity: { active: 128, maximumActive: 128, retained: 1000, maximumRetained: 1000 },
  });
  document.body.innerHTML = renderKnowledge(state);
  expect(document.body.textContent).toContain('Лимит квитанций исчерпан');
  expect(document.body.textContent).not.toContain('Недостаточно данных');
  expect(document.body.textContent).toContain('Все активные места L2 заняты');
  expect(document.body.textContent).toContain('Реестр ревизий L2 заполнен');
  expect(document.body.textContent).toContain(new Date('2026-03-01T10:30:00Z').toLocaleString('ru'));
  expect(document.body.textContent).toContain(new Date('2026-02-02T09:20:00Z').toLocaleString('ru'));
  expect(state.usage?.lastDeferredUtc).toBeNull();
  const idle = safeResponse({ ...state, usage: { maximumRequests: 8, namespaceRequests: 4, estimatedDaysToRequestLimit: -1 } });
  expect(renderKnowledge(idle)).toContain('Недостаточно данных');
});

it.each([1, 2])('replaces an obsolete page link with the effective page %i while preserving class and history', async current => {
  const previous = { url: location.href, state: history.state };
  const request = vi.fn(async () => Response.json({ ...unavailable(), status: 'available', offset: (current - 1) * 50,
    usage: { currentMetadata: current * 50 }, sources: [{ class: 'L13', preview: 'remaining', windows: [] }] }));
  vi.stubGlobal('fetch', request);
  try {
    history.replaceState({ marker: 'kept' }, '', '/knowledge?class=L13&page=3');
    document.body.innerHTML = await knowledgePage();
    expect(request).toHaveBeenCalledWith('/api/knowledge?page=3', expect.objectContaining({ cache: 'no-store' }));
    expect(location.search).toContain('page=3');
    const dispose = mountKnowledgePage(document.body);
    expect(location.search).toBe(current === 1 ? '?class=L13' : '?class=L13&page=2');
    expect(history.state).toEqual({ marker: 'kept' });
    expect(document.querySelector('[data-knowledge-recovered]')?.textContent).toContain(`Открыта страница ${current}`);
    expect(document.body.textContent).not.toContain('Страница 3 из');
    expect(document.querySelector('[data-knowledge-page="3"]')).toBeNull();
    expect(document.querySelector('[data-knowledge-item="L13"]')?.hasAttribute('hidden')).toBe(false);
    dispose?.();
  } finally {
    history.replaceState(previous.state, '', previous.url);
    vi.unstubAllGlobals();
  }
});

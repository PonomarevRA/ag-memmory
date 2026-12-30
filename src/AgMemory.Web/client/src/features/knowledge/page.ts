import { createCatalogSearchControls, type CatalogSearchRequest } from '@ag-design/components';
import { createI18n } from '@ag-design/components/i18n';
import { escapeHtml } from '../../shared/html.js';
import { load, type Knowledge, type Procedure, type Source, type Usage } from './api.js';

const classLabels: Record<string, string> = {Unclassified:'Без класса',L11:'Знания · L11',L12:'Процедуры · L12',L13:'Опыт · L13'};

const labels: Record<string, string> = { Helpful: 'Полезно', Harmful: 'Вредно', Irrelevant: 'Не относится к задаче', Outdated: 'Устарело',
  Incorrect: 'Ошибка в содержании', Applied: 'Агент сообщил о применении', ReportedSuccess: 'Успех со слов агента', VerifiedSuccess: 'Успех с зафиксированным подтверждением',
  Partial: 'Частичный результат', Failed: 'Неудача', NotApplicable: 'Не применимо', Unknown: 'Результат неизвестен',
  reported_content_issue: 'Сообщения об ошибке или устаревании', negative_agent_feedback_review_only: 'Негативные оценки агентов: нужна проверка' };

/** Presents the actionable steps first and preserves the stored line breaks. */
function renderProcedure(item: Procedure): string {
  return `<article class="ui-card" data-knowledge-item="L12" data-ag-width="fill">
    <details class="knowledge-procedure">
      <summary><strong>${escapeHtml(item.goal)}</strong><span class="muted">Версия ${item.revision}</span></summary>
      <div data-ag-width="content">
        <p>${escapeHtml(item.applicability)}</p>
        <h3>Предусловия</h3><p class="procedure-text">${escapeHtml(item.preconditions)}</p>
        <h3>Порядок действий</h3><p class="procedure-text">${escapeHtml(item.steps)}</p>
        <h3>Проверка результата</h3><p class="procedure-text">${escapeHtml(item.verification)}</p>
      </div>
    </details>
  </article>`;
}

/** Separates the source preview from observations about its reuse. */
function renderSource(item: Source): string {
  const windows = item.windows.map(window => {
    const utility = window.utility === null ? 'неизвестна' : `${Math.round(window.utility * 100)}%`;
    const period = window.days === 0 ? 'За всё время' : `${window.days} дн.`;
    return `<li>${period} · показано ${window.presented}, применено со слов агента ${window.applied}.
      Оценок ${window.ratingSampleSize}, меток задач ${window.selfReportedTasks}. Полезность ${utility}.</li>`;
  }).join('') || '<li>Пока нет наблюдений.</li>';
  return `<article class="ui-card" data-knowledge-item="${escapeHtml(item.class)}" data-ag-width="fill">
    <h3>${escapeHtml(classLabels[item.class] ?? item.class)} · версия ${item.sourceRevision}</h3>
    <p data-ag-width="content">${escapeHtml(item.preview)}</p>
    <details data-knowledge-observations><summary>Использование и оценки</summary>
      <p>${item.warmExcluded ? 'Исключено из тёплого набора' : 'Допускается в тёплый набор'}</p>
      <ul>${windows}</ul>
    </details>
  </article>`;
}

/** A page covers up to 50 eligible sources and 50 procedures. Shareable links retain the selected class. */
function pageUrl(page: number, selectedClass: string): string {
  const query = new URLSearchParams({ class: selectedClass });
  if (page > 1) query.set('page', String(page));
  return escapeHtml(`/knowledge?${query}`);
}

/** Keep navigation outside the filtered catalogue so even an empty page offers a way out. */
function renderPages(state: Knowledge, selectedClass: string): string {
  if (state.offset === 0 && !state.hasMore) return '';
  const page = Math.floor(state.offset / state.limit) + 1;
  const pages = Math.max(1, Math.ceil(Math.max(state.usage?.currentMetadata ?? 0, state.procedureCount) / state.limit));
  const link = (target: number, title: string) =>
    `<a class="ui-button" data-knowledge-page="${target}" href="${pageUrl(target, selectedClass)}">${title}</a>`;
  const links = [];
  if (page > 2) links.push(link(1, 'Первая'));
  if (page > 1) links.push(link(Math.min(page - 1, pages), 'Назад'));
  links.push(`<span aria-current="page">Страница ${page} из ${pages}</span>`);
  if (state.hasMore) links.push(link(page + 1, 'Далее'));
  if (page + 1 < pages) links.push(link(pages, 'Последняя'));
  return `<nav aria-label="Страницы каталога" class="knowledge-pages">${links.join(' ')}</nav>`;
}

/** Distinguish an exhausted quota from missing data even on an older host with no estimate. */
function receiptForecast(usage: Usage): string {
  if (usage.maximumRequests > 0 && usage.namespaceRequests >= usage.maximumRequests)
    return 'Лимит квитанций исчерпан. Новые операции требуют расширения хранилища квитанций.';
  if (!usage.estimatedDaysToRequestLimit) return 'Недостаточно данных для прогноза.';
  return `При таком темпе до лимита квитанций около ${usage.estimatedDaysToRequestLimit} дн.`;
}

/** Show which L2 resource is currently full without guessing the cause of past failures. */
function renderTaskCapacity(tasks: Knowledge['taskWorkingCapacity']): string {
  if (!tasks) return '';
  const warnings = [];
  if (tasks.maximumActive > 0 && tasks.active >= tasks.maximumActive)
    warnings.push('Все активные места L2 заняты. Новая задача сможет стать активной после освобождения места.');
  if (tasks.maximumRetained > 0 && tasks.retained >= tasks.maximumRetained)
    warnings.push('Реестр ревизий L2 заполнен. Для новых задач нужно увеличить его лимит.');
  return `<p>Задачи L2 · активны ${tasks.active} из ${tasks.maximumActive}, сохранены ревизии ${tasks.retained} из ${tasks.maximumRetained}. ${warnings.join(' ')}</p>`;
}

/** Keep profile change times separate from namespace-wide receipt growth. */
function renderUsage(state: Knowledge): string {
  const usage = state.usage;
  if (!usage) return '';
  const mib = (n: number) => (n / 1048576).toLocaleString('ru', { maximumFractionDigits: 2 });
  const date = (value: string) => new Date(value).toLocaleString('ru');
  const last = usage.lastClassificationUtc ? date(usage.lastClassificationUtc) : 'нет квитанции';
  const changed = usage.lastMutationUtc ? date(usage.lastMutationUtc) : 'нет данных';
  const deferred = usage.lastDeferredUtc ? `Последняя отсрочка из-за лимита квитанций — ${date(usage.lastDeferredUtc)}.` : '';
  return `<h3>Заполнение хранилища</h3>
    <p>Меток сохранено ${usage.storedMetadata}, актуальны ${usage.currentMetadata}, в архиве ${usage.coldMetadata}.
    В число актуальных входят и метки без класса. Последняя классификация — ${last}.</p>
    <p>Последнее успешное изменение в журнале профиля — ${changed}.</p>
    <p>Ожидают классификации ${usage.pendingClassifications}. Из них требуют проверки ${usage.awaitingReview}. ${deferred}</p>
    <p>В тёплом наборе L3 сохранено ${usage.storedWarm}, актуальны ${state.activeWarmCount}.</p>
    ${renderTaskCapacity(state.taskWorkingCapacity)}
    <p>Журнал знаний занимает ${mib(usage.databaseBytes)} из ${mib(usage.maximumDatabaseBytes)} МиБ.
    Квитанций во всех профилях журнала ${usage.namespaceRequests} из ${usage.maximumRequests}, за 7 дней добавлено ${usage.requestsLast7Days}. ${receiptForecast(usage)}</p>`;
}

/** Renders safe text and independent observations without turning agent reports into authoritative verification. */
export function renderKnowledge(state: Knowledge, selectedClass = 'All', requestedPage = 1): string {
  const header = '<header class="page-header"><p class="eyebrow">Проверяемый опыт</p><h1>Знания и процедуры</h1></header>';
  if (state.status !== 'available') return `<section>${header}<div class="status-banner status-banner--warning"><h2>Каталог знаний недоступен</h2><p>Проверьте соединение с локальным сервисом. <a href="/memory-status">Состояние памяти</a> поможет уточнить причину.</p><a class="ui-button" href="${pageUrl(Math.floor(state.offset / state.limit) + 1, selectedClass)}">Повторить загрузку</a></div></section>`;
  const metric = (label: string, count: number) => `<article class="memory-status-metric" data-ag-width="content" data-ag-width-min-em="4"><p>${label}</p><strong>${count}</strong></article>`;
  const counters = (values: Record<string, number>) => Object.entries(values).map(([key, count]) => `<li>${escapeHtml(labels[key] ?? key)}: ${count}</li>`).join('') || '<li>Пока нет наблюдений.</li>';
  const procedures = state.procedures.map(item => `<div class="knowledge-card-slot">${renderProcedure(item)}</div>`).join('');
  const sources = state.sources.map(item => `<div class="knowledge-card-slot">${renderSource(item)}</div>`).join('');
  const currentPage = Math.floor(state.offset / state.limit) + 1;
  const recovery = requestedPage > currentPage
    ? `<p role="status" data-knowledge-recovered="${currentPage}">Запрошенная страница недоступна. Открыта страница ${currentPage}.</p>` : '';
  return `<section class="knowledge-page" data-ag-width="fill">${header}<p data-ag-width="content">Поиск работает по загруженным карточкам. На странице до 50 процедур и до 50 актуальных блоков памяти. Для отдельного поиска по записям откройте <a href="/memory-reader">обозреватель памяти</a>.</p>
    ${recovery}
    ${renderPages(state, selectedClass)}
    <section class="knowledge-catalog" aria-label="Каталог знаний" data-knowledge-catalog data-initial-class="${escapeHtml(selectedClass)}" data-ag-width="fill">
      <div data-knowledge-controls data-ag-width="fill"></div>
      <p data-knowledge-empty hidden>Среди загруженных карточек совпадений нет. Измените запрос или сбросьте фильтр.</p>
      <section data-knowledge-group data-ag-width="fill"><h2>Каталог процедур</h2><div class="feature-grid">${procedures}</div></section>
      <section data-knowledge-group data-ag-width="fill"><h2>Текущие блоки памяти</h2><div class="feature-grid">${sources}</div></section>
    </section>
    ${renderPages(state, selectedClass)}
    <details class="knowledge-observations"><summary>Состояние знаний и наблюдения</summary>
      <div class="memory-status-grid">${metric('Классифицировано', state.classifiedCount)}${metric('Процедуры', state.procedureCount)}${metric('Случаи проблем', state.occurrenceCount)}${metric('Предъявления контекста', state.presentationCount)}${metric('Записи тёплого набора (TTL)', state.activeWarmCount)}</div>
      ${renderUsage(state)}
      <p>Рабочий контекст: ${state.workingSetActive ? 'активен' : 'отсутствует или истёк'}.</p>
      <p>Оценки и метки задач сообщают агенты; их независимость не подтверждена.</p>
      <section class="feature-grid"><article class="ui-card" data-ag-width="content"><h2>Оценки полезности</h2><ul>${counters(state.feedback)}</ul></article><article class="ui-card" data-ag-width="content"><h2>Результаты применения</h2><ul>${counters(state.applications)}</ul></article><article class="ui-card" data-ag-width="content"><h2>Очередь проверки</h2><ul>${counters(state.reviewReasons)}</ul></article></section>
    </details>
    <details class="memory-layers"><summary>Что означают уровни памяти?</summary><dl><dt>L1 · Личный контекст агента</dt><dd>Хранится у клиента.</dd><dt>L2 · Рабочий контекст</dt><dd>Ограниченный по времени контекст задачи.</dd><dt>L3 · Тёплый набор</dt><dd>Актуальные записи с TTL.</dd><dt>L10 · Сохранённые записи</dt><dd>Основное хранилище.</dd><dt>L11 / L12 / L13</dt><dd>Знания, процедуры и опыт. Ноль здесь не означает, что основная память пуста.</dd></dl></details></section>`;
}

/** Fetches the local read-only catalogue for the current route. */
export async function knowledgePage(): Promise<string> {
  const query = new URLSearchParams(location.search);
  const requested = query.get('class') ?? 'All';
  const number = Number(query.get('page'));
  const page = Number.isSafeInteger(number) && number > 0 && number <= 40_000_000 ? number : 1;
  const selectedClass = Object.hasOwn(classLabels, requested) ? requested : 'All';
  return renderKnowledge(await load(page), selectedClass, page);
}

/** Mounts the shared local search control over the current bounded catalogue and releases its listeners on navigation. */
export function mountKnowledgePage(root: HTMLElement): (() => void) | undefined {
  const catalog = root.querySelector<HTMLElement>('[data-knowledge-catalog]');
  const host = catalog?.querySelector<HTMLElement>('[data-knowledge-controls]');
  if (!catalog || !host) return undefined;
  // The router only mounts the latest response. A late fetch must never rewrite another route's URL.
  const recovered = root.querySelector<HTMLElement>('[data-knowledge-recovered]')?.dataset.knowledgeRecovered;
  if (recovered && location.pathname === '/knowledge') {
    const url = new URL(location.href);
    if (recovered === '1') url.searchParams.delete('page');
    else url.searchParams.set('page', recovered);
    history.replaceState(history.state, '', url);
  }
  const groups = Array.from(catalog.querySelectorAll<HTMLElement>('[data-knowledge-group]')).map(element => ({
    element,
    entries: Array.from(element.querySelectorAll<HTMLElement>('[data-knowledge-item]')).map(card => ({
      card, searchText: knowledgeSearchText(card),
    })),
  }));
  const empty = catalog.querySelector<HTMLElement>('[data-knowledge-empty]');
  const initial = catalog.dataset.initialClass ?? 'All';
  const controls = createCatalogSearchControls({
    document: host.ownerDocument, i18n: createI18n({ locale: 'ru' }),
    label: 'Поиск по загруженным карточкам', mode: 'instant',
    facets: [{ id: 'class', label: 'Класс', options: Object.entries(classLabels).map(([value, label]) => ({ value, label })) }],
    filters: initial in classLabels ? { class: [initial] } : {},
    onChange: applySearch,
  });
  controls.element.dataset.agWidth = 'fill';
  host.replaceChildren(controls.element);
  applySearch({ ...controls.state.applied, revision: controls.state.revision });
  return () => controls.dispose();

  /** Filters only the loaded catalogue. The host keeps ranking, data and URL ownership. */
  function applySearch(request: CatalogSearchRequest): void {
    const terms = request.query.trim().toLocaleLowerCase('ru').split(/\s+/).filter(Boolean);
    const classes = request.filters.class ?? [];
    for (const link of root.querySelectorAll<HTMLAnchorElement>('[data-knowledge-page]')) {
      const target = Number(link.dataset.knowledgePage);
      const params = new URLSearchParams({ class: classes[0] ?? 'All' });
      if (target > 1) params.set('page', String(target));
      link.href = `/knowledge?${params}`;
    }
    let total = 0;
    for (const group of groups) {
      let visible = 0;
      for (const { card, searchText } of group.entries) {
        const matches = (!classes.length || classes.includes(card.dataset.knowledgeItem ?? ''))
          && terms.every(term => searchText.includes(term));
        card.hidden = !matches;
        card.closest<HTMLElement>('.knowledge-card-slot')?.toggleAttribute('hidden', !matches);
        if (matches) visible++;
      }
      group.element.hidden = visible === 0;
      total += visible;
    }
    if (empty) empty.hidden = total !== 0;
    controls.report({ revision: request.revision, status: 'ready', total });
  }
}


/** Indexes the card's text without expanding or searching reuse diagnostics. */
function knowledgeSearchText(card: HTMLElement): string {
  const content = card.cloneNode(true) as HTMLElement;
  content.querySelector('[data-knowledge-observations]')?.remove();
  return (content.textContent ?? '').toLocaleLowerCase('ru');
}

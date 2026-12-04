// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

'use strict';

// The page shows what the local backend observed. It holds no credential and builds no service URL.
// Identifiers arrive as strings and stay strings: an education organization ID is a 64-bit integer,
// which a JavaScript number cannot hold exactly. They are compared with BigInt and never converted.

// ---------------------------------------------------------------------------------------------
// The presentation: five steps, their tickets, and what to say
// ---------------------------------------------------------------------------------------------

const STEPS = [
  {
    id: 'create',
    title: 'Create data store',
    tickets: [1437, 1438, 1439],
    kinds: ['create-store', 'use-store'],
    relevant: ['edge-cms-job', 'edge-job-db'],
    lead: 'One POST. A durable job provisions a database from a trusted template and publishes its registration.',
    say: [
      'The Configuration Service accepts the request with 202: the job ID is in the body, and Location is the managed record.',
      'Three different things with three IDs: the managed record, the job, and the ordinary registration the Ed-Fi API routes by.',
      'Sample selects the populated template package; Minimal is schema and descriptors only.',
    ],
    explain: [
      'While the job runs, the worker copies the allowlisted package, verifies its signed attestation against the trust policy, checks its manifest against the deployment, restores it under a staging name, validates it, renames it, and writes the ownership marker last. This page sees only the job and record statuses.',
      'The job is a row in the Configuration Service database (DMS-1437): it survives a restart, is claimed under a lease, and retries with backoff.',
      'A fast job can go from Pending to Completed between two polls. Created does not assign a client or refresh education organizations; the dashboard creates an Ed-Fi API application for the store afterwards, as preparation does.',
    ],
  },
  {
    id: 'explore',
    title: 'Explore organizations',
    tickets: [1440],
    kinds: ['explore', 'refusals'],
    relevant: ['edge-dms-db'],
    lead: 'Read the store\'s education organizations the way the Configuration Service does: through the Ed-Fi API.',
    say: [
      'The Configuration Service never opens a data store\'s tables. The Ed-Fi API serves a service-only projection and advertises it in Discovery.',
      'The read uses a dedicated credential whose claim set grants one thing: Read on the projection.',
      'Pages follow an opaque cursor until it is null. Identifiers are 64-bit and stay exact, in the browser too.',
    ],
    explain: [
      'A cursor is bound to this data store and contract version, and it expires. If the set changes mid-read, DMS answers 409 and the reader starts over, so a read is all of one set or nothing.',
      'Four core types are projected: State Education Agency, Education Service Center, Local Education Agency and School. parentId is the direct parent.',
    ],
  },
  {
    id: 'school',
    title: 'Add demo school',
    tickets: [1441],
    kinds: ['add-school'],
    relevant: ['edge-dms-db'],
    lead: 'Create one school through the Ed-Fi API, then compare live data with the published snapshot.',
    say: [
      'A change made through the Ed-Fi API is live in DMS immediately.',
      'The snapshot the Configuration Service publishes does not change until a refresh reads the projection again.',
    ],
    explain: [
      'Each tenant also has a refresh schedule (every 60 minutes by default). If it fires between these requests, the school is already published, and the page says so.',
    ],
  },
  {
    id: 'refresh',
    title: 'Refresh snapshot',
    tickets: [1437, 1441],
    kinds: ['refresh-store', 'refresh-all'],
    relevant: ['edge-cms-job', 'edge-job-dms', 'edge-dms-db'],
    lead: 'Queue a refresh job, poll it, and read the tenant aggregate again.',
    say: [
      'Same durable queue as the create: 202, a job ID, and this time Location is the job itself.',
      'The aggregate is as fresh as the last successful refresh, not live. That is the consistency model.',
      'Tenant selection is routing and partitioning, not an authorization boundary.',
    ],
    explain: [
      'The job takes a lease on the store, reads every page of the projection, and replaces the snapshot in one publication.',
      'If a refresh fails, the store keeps its previous complete snapshot; a refresh of every store still publishes the stores it could read.',
    ],
  },
  {
    id: 'delete',
    title: 'Delete data store',
    tickets: [1438, 1439],
    kinds: ['delete-store'],
    relevant: ['edge-cms-job', 'edge-job-db'],
    lead: 'Managed deletion of a store this demo created. It does not stop the environment.',
    say: [
      'Deletion mirrors creation: 202 with a job ID in the body, and no Location.',
      'The database and the routing registration go; the managed record stays as a Deleted tombstone.',
      'The physical database name stays reserved, so every run uses a fresh name.',
    ],
    explain: [
      'The worker drops the database only after checking it carries this record\'s ownership marker; a matching name is never enough.',
      'The dashboard deletes only a store recorded in the demo state whose managed record still carries the recorded name, and only through the managed endpoint.',
    ],
  },
];

const TYPE_NAMES = {
  'edfi.StateEducationAgency': 'SEA',
  'edfi.EducationServiceCenter': 'ESC',
  'edfi.LocalEducationAgency': 'LEA',
  'edfi.School': 'School',
};

const view = {
  environment: null,
  operation: null,
  story: null,
  tenant: null,
  selected: null,
  entries: new Map(),
  revision: 0,
  offline: false,
  starting: false,
  template: 'Sample',
  lastOperation: null,
  // Steps the presenter opened or closed by hand. Without an entry, a step is open until it is done.
  stepOpen: {},
};

// ---------------------------------------------------------------------------------------------
// Small helpers
// ---------------------------------------------------------------------------------------------

const $ = (id) => document.getElementById(id);

function h(tag, props, ...children) {
  const element = document.createElement(tag);
  for (const [name, value] of Object.entries(props || {})) {
    if (value == null || value === false) continue;
    if (name === 'class') element.className = value;
    else if (name.startsWith('on')) element.addEventListener(name.slice(2), value);
    else if (value === true) element.setAttribute(name, '');
    else element.setAttribute(name, value);
  }
  for (const child of children.flat(Infinity)) {
    if (child == null || child === false) continue;
    element.append(child.nodeType ? child : document.createTextNode(String(child)));
  }
  return element;
}

const signatures = new WeakMap();
function renderIfChanged(element, data, build) {
  const signature = JSON.stringify(data);
  if (signatures.get(element) === signature) return false;
  signatures.set(element, signature);
  element.replaceChildren(...[build()].flat(Infinity).filter(Boolean));
  return true;
}

function clock(iso) {
  if (!iso) return '';
  const date = new Date(iso);
  const pad = (number, width = 2) => String(number).padStart(width, '0');
  return `${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}.${pad(date.getMilliseconds(), 3)}`;
}

// Numeric order of identifiers that may exceed what a JavaScript number holds.
function byId(a, b) {
  try {
    const left = BigInt(a.id), right = BigInt(b.id);
    return left < right ? -1 : left > right ? 1 : 0;
  } catch {
    return a.id.localeCompare(b.id);
  }
}

function remember(name, value) {
  try { localStorage.setItem(name, value); } catch { /* storage is a convenience only */ }
}
function recall(name) {
  try { return localStorage.getItem(name); } catch { return null; }
}

let toastTimer = 0;
function toast(message) {
  const element = $('toast');
  element.textContent = message;
  element.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { element.hidden = true; }, 6000);
}

const tickets = (numbers) => h('span', { class: 'tickets' }, numbers.map((n) => h('span', { class: `ticket t${n}` }, `DMS-${n}`)));
const observedTag = () => h('span', { class: 'tag observed', title: 'From real responses' }, 'Observed');
const explainedTag = () => h('span', { class: 'tag explained', title: 'Not visible to this page' }, 'Explanation');

function statusChip(status) {
  if (!status) return h('span', { class: 'chip gone' }, 'unknown');
  const tone = status === 'Created' || status === 'Completed' ? 'ok'
    : status === 'Deleted' ? 'gone'
    : /Failed|Error/.test(status) ? 'bad'
    : 'busy';
  return h('span', { class: `chip ${tone}` }, status);
}

function statusTrail(statuses) {
  if (!statuses || statuses.length === 0) return h('span', { class: 'muted' }, 'none observed yet');
  return h('span', { class: 'chips' }, statuses.map((status, index) => [
    index > 0 && h('span', { class: 'arrow', 'aria-hidden': 'true' }, '\u2192'),
    statusChip(status),
  ]));
}

// ---------------------------------------------------------------------------------------------
// What is selected, and what each action needs
// ---------------------------------------------------------------------------------------------

function selectedStore() {
  const id = view.selected;
  // Nothing recorded is presented as the demo's own until the state is proven to describe this catalog.
  if (!id || (view.environment && !view.environment.state.ok)) return null;
  const listed = view.environment?.stores.find((store) => store.manageId === id) || null;
  const observed = view.story?.manageId === id ? view.story.store : null;
  if (!listed && !observed) return null;
  // The newer of the two readings of the lifecycle status wins.
  const storyIsNewer = observed && (!view.environment || observed.readAt > view.environment.checkedAt || running());
  return {
    manageId: id,
    name: observed?.name ?? listed?.name,
    template: observed?.template ?? listed?.template,
    status: (storyIsNewer ? observed.status : listed?.status) ?? observed?.status ?? listed?.status,
    dataStoreId: observed?.dataStoreId ?? listed?.dataStoreId,
    databaseName: observed?.databaseName ?? listed?.databaseName,
    origin: observed?.origin ?? listed?.origin,
    tracking: listed?.tracking ?? 'live',
  };
}

const running = () => view.operation?.state === 'running';

function blocked(action) {
  const environment = view.environment;
  if (view.offline) return 'The dashboard backend is not answering.';
  if (!environment) return 'Checking the environment.';
  if (running() || view.starting) return 'Another step is running.';
  if (!environment.cms.ok) return 'The Configuration Service is not ready.';
  if (!environment.state.ok) return 'The demo state does not describe this environment.';
  if (action === 'create-store' || action === 'refresh-all' || action === 'use-store') return null;

  const store = selectedStore();
  if (!store) return 'Create or select a data store first.';
  if (store.tracking !== 'live' || store.status === 'Deleted') return 'This store has been deleted. Create a new one.';
  if (store.status !== 'Created') return `The store is ${store.status || 'not provisioned'}, not Created.`;
  if (action !== 'delete-store' && action !== 'refresh-store' && !environment.dms.ok) return 'The Ed-Fi API is not ready.';
  if (action === 'add-school' && store.template !== 'Sample') return 'Needs a Sample store: Minimal has no district to attach a school to.';
  return null;
}

// ---------------------------------------------------------------------------------------------
// Talking to the local backend
// ---------------------------------------------------------------------------------------------

async function start(kind, payload) {
  if (view.starting || running()) return;
  view.starting = true;
  render();
  try {
    const response = await fetch(`/api/operations/${kind}`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Demo-Dashboard': '1' },
      body: JSON.stringify(payload || {}),
    });
    const body = await response.json().catch(() => ({}));
    if (response.status === 202) view.operation = body;
    else toast(body.message || `The dashboard backend answered HTTP ${response.status}.`);
  } catch {
    toast('The dashboard backend did not answer. Is it still running?');
  } finally {
    view.starting = false;
    render();
  }
}

async function loadEnvironment() {
  try {
    const response = await fetch('/api/environment', { cache: 'no-store' });
    view.environment = await response.json();
    view.selected = view.selected ?? view.environment.selectedManageId;
  } catch {
    /* pollState reports the backend as offline */
  }
  render();
}

async function pollState() {
  try {
    const response = await fetch(`/api/state?after=${view.revision}`, { cache: 'no-store' });
    const state = await response.json();
    view.offline = false;

    const fresh = [];
    for (const entry of state.entries) {
      if (!view.entries.has(entry.id) && entry.kind === 'request') fresh.push(entry);
      view.entries.set(entry.id, entry);
    }
    view.revision = state.revision;
    const previous = view.operation;
    view.operation = state.operation;
    view.story = state.story;
    view.tenant = state.tenant;
    if (state.selectedManageId && state.selectedManageId !== view.selected) view.stepOpen = {};
    view.selected = state.selectedManageId ?? view.selected;

    renderFeed(state.entries);
    fresh.forEach((entry) => pulse(entry.target === 'CMS' ? 'edge-dash-cms' : 'edge-dash-dms'));

    // The moment an operation ends: read the environment again, and bring its result into view.
    const ended = previous?.state === 'running' && state.operation?.state !== 'running';
    const endedUnseen = !previous && state.operation && state.operation.state !== 'running' && view.lastOperation !== state.operation.id;
    if (ended || endedUnseen) {
      // A step that has just run goes back to its default position, which for a completed step is collapsed.
      const ranStep = STEPS.find((step) => step.kinds.includes(state.operation.kind));
      if (ended && ranStep) delete view.stepOpen[ranStep.id];
      loadEnvironment();
      if (ended) requestAnimationFrame(() => revealResult(state.operation));
    }
    view.lastOperation = state.operation?.id ?? null;
  } catch {
    view.offline = true;
  }
  render();
  setTimeout(pollState, running() ? 600 : 1500);
}

// ---------------------------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------------------------

function render() {
  renderHealth();
  renderBanner();
  renderSummary();
  renderDiagram();
  renderSteps();
  renderResults();
}

function renderHealth() {
  for (const [id, health, name] of [['cms-health', view.environment?.cms, 'Configuration Service'], ['dms-health', view.environment?.dms, 'Ed-Fi API']]) {
    const element = $(id);
    element.className = `health ${health ? (health.ok ? 'ok' : 'bad') : ''}`;
    element.title = health ? `${health.baseUrl}\n${health.message}` : 'Not checked yet';
    element.lastChild.textContent = `${name}: ${health ? (health.ok ? 'ready' : 'not ready') : 'checking'}`;
  }
}

function renderBanner() {
  const environment = view.environment;
  const banner = $('banner');
  let content = null;
  if (view.offline) {
    content = [h('strong', null, 'The dashboard backend is not answering. '), 'Start it again with "dotnet run" in the dashboard folder; nothing on this page is live until it answers.'];
  } else if (environment && !environment.cms.ok) {
    content = [h('strong', null, 'The Configuration Service is not ready. '), environment.cms.message];
  } else if (environment && !environment.state.ok) {
    content = [
      h('strong', null, 'The demo state cannot be used; every action is disabled. '),
      environment.state.message,
      environment.state.recovery && h('code', null, environment.state.recovery),
    ];
  } else if (environment && !environment.dms.ok) {
    content = [h('strong', null, 'The Ed-Fi API is not ready. '), environment.dms.message];
  }
  banner.hidden = !content;
  renderIfChanged(banner, [view.offline, environment?.cms, environment?.dms, environment?.state], () => content || []);
}

function renderSummary() {
  const store = selectedStore();
  const environment = view.environment;
  renderIfChanged($('summary'), [store, environment?.tenant, environment?.state.environmentId, !!environment], () => {
    if (!environment) return h('p', { class: 'empty' }, 'Checking the environment\u2026');
    const fact = (label, value, extra) => h('div', { class: `fact ${extra?.wide ? 'wide' : ''}` },
      h('h4', null, label), h('b', { class: extra?.mono ? 'mono' : null }, value), extra?.small && h('small', null, extra.small));
    if (!store) {
      return [
        fact('Selected data store', 'None yet', { wide: true, small: 'Create one in step 1, or use the store preparation made.' }),
        fact('Tenant', environment.tenant, { small: 'single-tenant mode' }),
      ];
    }
    return [
      fact('Selected data store', store.name, {
        wide: true,
        small: store.origin === 'dashboard' ? 'created from this dashboard' : 'created by the PowerShell scripts (preparation or demo 02)',
      }),
      fact('Template', store.template),
      fact('Management ID', store.manageId, { mono: true, small: '/v3/dataStores/manage/{id}' }),
      fact('Ordinary data store ID', store.dataStoreId ?? '\u2014', { mono: true, small: store.dataStoreId ? 'what the Ed-Fi API routes by' : 'linked when provisioning finishes' }),
      h('div', { class: 'fact' }, h('h4', null, 'Lifecycle state'), h('b', null, statusChip(store.status)), h('small', null, 'as the managed record reports it')),
      fact('Tenant', environment.tenant, { small: 'single-tenant mode' }),
    ];
  });
}

function pulse(edgeId) {
  const edge = $(edgeId);
  edge.classList.remove('pulse');
  void edge.getBoundingClientRect();
  edge.classList.add('pulse');
}

function renderDiagram() {
  // Explained edges are marked as relevant to the step being run. Nothing is animated along them:
  // the page cannot see inside the services.
  const kind = view.operation?.kind;
  const step = STEPS.find((candidate) => candidate.kinds.includes(kind));
  const relevant = new Set(step && kind !== 'use-store' ? step.relevant : []);
  for (const edge of document.querySelectorAll('#diagram .edge.explained')) {
    const on = relevant.has(edge.id);
    edge.classList.toggle('relevant', on);
    edge.setAttribute('marker-end', `url(#arrow-${on ? 'relevant' : 'explained'})`);
  }

  // What was observed about the most recent job: the statuses its polls returned.
  const jobPolls = [...view.entries.values()].filter((entry) => entry.observed?.startsWith('job '));
  let jobText = 'no job polled yet';
  if (jobPolls.length > 0) {
    const last = jobPolls[jobPolls.length - 1];
    const trail = jobPolls.filter((entry) => entry.path === last.path).map((entry) => entry.observed.slice(4));
    jobText = trail.join(' \u2192 ');
  }
  $('job-observed').textContent = jobText;
  $('node-job').classList.toggle('active', running() && relevant.has('edge-cms-job'));

  const requests = [...view.entries.values()].filter((entry) => entry.kind === 'request');
  const count = (target) => requests.filter((entry) => entry.target === target).reduce((sum, entry) => sum + entry.count, 0);
  $('cms-observed').textContent = `${count('CMS')} requests observed`;
  $('dms-observed').textContent = `${count('DMS')} requests observed`;

  const store = selectedStore();
  const database = store?.databaseName;
  $('db-observed').textContent = !database ? '' : database.length > 25 ? `${database.slice(0, 24)}\u2026` : database;
}

function renderSteps() {
  const store = selectedStore();
  const environment = view.environment;
  const done = new Set(view.story?.manageId === view.selected ? view.story.done : []);
  const signature = [store, done.size, [...done], view.operation, view.starting, view.offline, view.template, view.stepOpen, environment?.stores, environment?.cms.ok, environment?.dms.ok, environment?.state.ok];

  renderIfChanged($('story'), signature, () => STEPS.map((step, index) => {
    const mine = step.kinds.includes(view.operation?.kind);
    const state = mine && running() ? 'running' : mine && view.operation.state === 'failed' ? 'failed' : done.has(step.id) ? 'done' : 'idle';
    const stateLine = state === 'running' ? `Running: ${view.operation.title}`
      : state === 'failed' ? 'The last run of this step failed; see the results panel.'
      : state === 'done' ? 'Done for the selected store.'
      : null;
    // A step is open until it has run; then it folds away, and the presenter can open it again.
    const open = view.stepOpen[step.id] ?? state !== 'done';
    const bodyId = `step-body-${step.id}`;

    return h('article', { class: `step ${state} ${open ? 'open' : 'collapsed'}` },
      h('div', { class: 'number', 'aria-hidden': 'true' },
        state === 'done' ? '\u2713' : state === 'running' ? h('span', { class: 'spinner' }) : index + 1),
      h('h3', { class: 'step-heading' },
        h('button', {
          class: 'step-toggle', type: 'button', 'aria-expanded': String(open), 'aria-controls': bodyId,
          title: open ? 'Collapse this step' : 'Expand this step',
          onclick: () => { view.stepOpen[step.id] = !open; render(); },
        },
          h('span', { class: 'step-title' }, step.title),
          tickets(step.tickets),
          h('span', { class: 'chevron', 'aria-hidden': 'true' }))),
      stateLine && h('p', { class: 'state-line' }, stateLine),
      open && h('div', { class: 'step-body', id: bodyId },
        h('p', { class: 'lead' }, step.lead),
        stepControls(step, store),
        h('div', { class: 'notes' },
          h('div', { class: 'say' }, h('h4', null, 'Say'), h('ul', null, step.say.map((line) => h('li', null, line)))),
          h('div', { class: 'explain' }, h('h4', null, 'Explanation \u2014 not observed by this page'), h('ul', null, step.explain.map((line) => h('li', null, line)))))),
    );
  }));
}

function actionButton(label, kind, payload, style = 'primary', onclick = null) {
  const reason = blocked(kind);
  const busy = running() && view.operation.kind === kind;
  return h('button', {
    class: `button ${style}`, type: 'button', disabled: !!reason, title: reason,
    onclick: onclick || (() => start(kind, payload)),
  }, busy && h('span', { class: 'spinner', 'aria-hidden': 'true' }), label);
}

function stepControls(step, store) {
  const id = store?.manageId;
  const why = (kind) => {
    const reason = blocked(kind);
    return reason && !running() && !view.starting ? h('p', { class: 'why' }, reason) : null;
  };

  if (step.id === 'create') {
    const others = (view.environment?.stores || []).filter((candidate) => candidate.tracking === 'live' && candidate.manageId !== id);
    const select = h('select', { 'aria-label': 'A store this demo already created' },
      others.map((candidate) => h('option', { value: candidate.manageId },
        `${candidate.name} \u2014 ${candidate.template}, ${candidate.status || 'status unknown'}, ${candidate.origin === 'dashboard' ? 'created here' : 'from the PowerShell scripts'}`)));
    return [
      h('div', { class: 'options', role: 'radiogroup', 'aria-label': 'Template' },
        ['Sample', 'Minimal'].map((template) => h('label', null,
          h('input', {
            type: 'radio', name: 'template', value: template, checked: view.template === template,
            onchange: () => { view.template = template; render(); },
          }),
          template === 'Sample' ? 'Sample (populated; the main story)' : 'Minimal (schema and descriptors)'))),
      h('div', { class: 'actions' }, actionButton('Create data store', 'create-store', { template: view.template })),
      h('p', { class: 'why' }, 'A fresh name is generated each time: retired database names stay reserved.'),
      why('create-store'),
      others.length > 0 && h('div', { class: 'alternative' },
        h('span', null, 'Alternative: use a store this demo already created, such as the Sample store preparation made.'),
        select,
        h('div', { class: 'actions' }, actionButton('Use this store', 'use-store', null, 'quiet', () => start('use-store', { manageId: select.value })))),
    ];
  }
  if (step.id === 'explore') {
    return [
      h('div', { class: 'actions' },
        actionButton('Explore organizations', 'explore', { manageId: id }),
        actionButton('Optional: show the two refusals', 'refusals', { manageId: id }, 'quiet')),
      why('explore'),
    ];
  }
  if (step.id === 'school') {
    return [h('div', { class: 'actions' }, actionButton('Add demo school', 'add-school', { manageId: id })), why('add-school')];
  }
  if (step.id === 'refresh') {
    return [
      h('div', { class: 'actions' },
        actionButton('Refresh this store', 'refresh-store', { manageId: id }),
        actionButton('Refresh every store', 'refresh-all', null, 'quiet')),
      why('refresh-store'),
    ];
  }
  return [
    h('div', { class: 'actions' }, actionButton('Delete data store\u2026', 'delete-store', null, 'danger', () => confirmDelete(store))),
    why('delete-store'),
  ];
}

function confirmDelete(store) {
  if (!store) return;
  const dialog = $('confirm');
  $('confirm-text').replaceChildren(
    'The managed store ', h('b', null, store.name), ` (management ID ${store.manageId}) and its database will be deleted through the managed lifecycle endpoint. The environment keeps running.`);
  $('confirm-note').textContent = store.origin === 'dashboard'
    ? 'This store was created from this dashboard.'
    : 'This is the store the PowerShell demos use. After deleting it, run ./Prepare-DemoEnvironment.ps1 before running them again; it creates a new one.';
  dialog.returnValue = 'cancel';
  dialog.onclose = () => {
    if (dialog.returnValue === 'delete') start('delete-store', { manageId: store.manageId, confirmName: store.name });
  };
  dialog.showModal();
}

// ---------------------------------------------------------------------------------------------
// Results
// ---------------------------------------------------------------------------------------------

function renderResults() {
  const story = view.story?.manageId === view.selected ? view.story : null;
  const operation = view.operation;
  renderIfChanged($('results'), [story, view.tenant, operation, view.selected], () => {
    const cards = [
      operationCard(operation),
      story?.deletion && deletionCard(story),
      story?.store && storeCard(story.store),
      story?.organizations && organizationsCard(story),
      story?.refusals && refusalsCard(story.refusals),
      story?.comparison && comparisonCard(story),
      view.tenant && tenantCard(view.tenant),
    ].flat().filter(Boolean);
    if (cards.length === 0) {
      cards.push(h('div', { class: 'card placeholder' }, 'Results appear here as each step runs. Start with step 1.'));
    }
    return cards;
  });
}

function operationCard(operation) {
  if (!operation) return null;
  if (operation.state === 'running') {
    return h('div', { class: 'card progress', id: 'card-operation' },
      h('p', { class: 'what' }, h('span', { class: 'spinner', 'aria-hidden': 'true' }), ` ${operation.title}`),
      h('small', null, operation.phase ? `The dashboard is: ${operation.phase.toLowerCase()}.` : 'Starting.',
        ' This line names the request the dashboard is making; observed job and record statuses are listed below and in the activity feed.'));
  }
  const cards = [];
  if (operation.state === 'failed') {
    cards.push(h('div', { class: 'card failure', id: 'card-operation' },
      h('h3', null, `${operation.title} failed`),
      h('p', null, operation.error),
      operation.hint && h('p', { class: 'hint' }, operation.hint),
      h('p', { class: 'hint' }, operation.staleState
        ? 'Nothing was changed or deleted.'
        : 'The demo state file keeps every record whose deletion was not confirmed, so the step can be run again.')));
  }
  if (operation.warnings.length > 0) {
    cards.push(h('div', { class: 'card warnings' }, h('h3', null, 'Warnings'), h('ul', null, operation.warnings.map((warning) => h('li', null, warning)))));
  }
  return cards;
}

function acceptedFacts(accepted, locationMeaning) {
  if (!accepted) return [];
  return [
    h('dt', null, 'Accepted'), h('dd', null, h('span', { class: 'chip ok' }, `${accepted.status} Accepted`), ` at ${clock(accepted.at)}`),
    h('dt', null, 'Job ID (body)'), h('dd', null, h('code', null, accepted.jobId)),
    h('dt', null, 'Location'), h('dd', null, accepted.location ? [h('code', null, accepted.location), h('small', { class: 'muted' }, ` \u2014 ${locationMeaning}`)] : h('span', { class: 'muted' }, 'none: the job ID is in the body')),
    accepted.message && [h('dt', null, 'Message'), h('dd', null, accepted.message)],
  ];
}

function storeCard(store) {
  return h('div', { class: 'card', id: 'card-store' },
    h('div', { class: 'card-head' }, h('h2', null, 'Data store'), observedTag(), tickets([1437, 1438, 1439])),
    h('dl', { class: 'facts' },
      h('dt', null, 'Name'), h('dd', null, store.name),
      h('dt', null, 'Lifecycle state'), h('dd', null, statusChip(store.status)),
      h('dt', null, 'Template'), h('dd', null, store.template),
      h('dt', null, 'Management ID'), h('dd', null, h('code', null, store.manageId)),
      h('dt', null, 'Database'), h('dd', null, store.databaseName ? h('code', null, store.databaseName) : h('span', { class: 'muted' }, 'not linked yet')),
      h('dt', null, 'Ordinary data store ID'), h('dd', null, store.dataStoreId ? h('code', null, store.dataStoreId) : h('span', { class: 'muted' }, 'not linked yet'))),
    store.accepted && [
      h('h4', { class: 'subhead' }, 'The create request'),
      h('dl', { class: 'facts' },
        acceptedFacts(store.accepted, 'the managed record, not the job'),
        h('dt', null, 'Job statuses'), h('dd', null, statusTrail(store.jobStatuses)),
        h('dt', null, 'Record statuses'), h('dd', null, statusTrail(store.recordStatuses))),
    ],
    store.ordinary && [
      h('h4', { class: 'subhead' }, 'The linked ordinary registration'),
      h('dl', { class: 'facts' },
        h('dt', null, 'ID'), h('dd', null, h('code', null, store.ordinary.id)),
        h('dt', null, 'Name'), h('dd', null, store.ordinary.name),
        h('dt', null, 'Type, provider'), h('dd', null, `${store.ordinary.dataStoreType}, ${store.ordinary.provider}`),
        h('dt', null, 'Connection string'), h('dd', { class: 'muted' }, 'withheld by the dashboard backend')),
    ],
    store.accepted && h('p', { class: 'explain-line' }, explainedTag(),
      'The statuses above are what polls returned. Which internal step (trust check, restore, validation, rename) was running at any moment is not visible here, and a fast job can skip a status between polls.'));
}

function organizationNode(organization, children, school) {
  const isNew = school && organization.id === school.id;
  const isParent = school && organization.id === school.parentId;
  return h('li', null,
    h('div', { class: `org ${isNew ? 'new' : ''} ${isParent ? 'parent-of-new' : ''}` },
      h('span', { class: 'type' }, TYPE_NAMES[organization.type] || organization.type),
      h('span', { class: 'name' }, organization.name || '(no name)'),
      h('span', { class: 'id' }, organization.id),
      isNew && h('span', { class: 'flag' }, 'new school'),
      isParent && h('span', { class: 'flag soft' }, 'its parent'),
      h('span', { class: 'parent' }, organization.parentId ? `parent ${organization.parentId}` : 'no parent')),
    children.length > 0 && h('ul', null, children));
}

function organizationTree(items, school) {
  const known = new Set(items.map((item) => item.id));
  const childrenOf = new Map();
  for (const item of [...items].sort(byId)) {
    const parent = item.parentId && known.has(item.parentId) ? item.parentId : '';
    if (!childrenOf.has(parent)) childrenOf.set(parent, []);
    childrenOf.get(parent).push(item);
  }
  const build = (parent) => (childrenOf.get(parent) || []).map((item) => organizationNode(item, build(item.id), school));
  return h('ul', { class: 'tree' }, build(''));
}

function checkList(checks) {
  return h('ul', { class: 'checks' }, checks.map((check) => h('li', { class: check.ok ? 'ok' : 'bad' },
    h('span', { class: 'mark' }, check.ok ? '\u2713' : '\u2717'),
    h('span', null, check.label, check.detail && h('small', null, ` (${check.detail})`)))));
}

function organizationsCard(story) {
  const organizations = story.organizations;
  const byType = new Map();
  for (const item of organizations.items) byType.set(item.type, (byType.get(item.type) || 0) + 1);
  const counts = [...byType].map(([type, count]) => `${count} ${TYPE_NAMES[type] || type}`).join(', ');
  return h('div', { class: 'card', id: 'card-organizations' },
    h('div', { class: 'card-head' }, h('h2', null, 'Education organizations, live from the Ed-Fi API'), observedTag(), tickets([1440])),
    h('p', { class: 'source' },
      `${organizations.items.length} organizations (${counts || 'none'}) read at ${clock(organizations.readAt)} in ${organizations.requests} `,
      `${organizations.requests === 1 ? 'request' : 'requests'}`,
      organizations.pageSize ? ` of at most ${organizations.pageSize} items, following nextCursor to null.` : ' at the server\'s default page size.',
      h('br'), 'Endpoint from Discovery: ', h('code', null, organizations.endpoint), organizations.contractVersion && ` \u00b7 ${organizations.contractVersion}`),
    organizations.items.length > 0
      ? organizationTree(organizations.items, story.school)
      : h('p', { class: 'muted' }, 'The projection returned no education organizations for this store.'),
    checkList(organizations.checks));
}

function refusalsCard(refusals) {
  return h('div', { class: 'card', id: 'card-refusals' },
    h('div', { class: 'card-head' }, h('h2', null, 'Requests the projection refuses'), observedTag(), tickets([1440])),
    checkList(refusals),
    h('p', { class: 'explain-line' }, explainedTag(), 'Assignment to the data store is not enough: the service claim is what authorizes the read, and no shipped claim set grants it.'));
}

function comparisonCard(story) {
  const { before, live, after, accepted, jobStatuses, note } = story.comparison;
  const school = story.school;
  const all = new Map();
  for (const snapshot of [before, live, after]) for (const item of snapshot?.items || []) all.set(item.id, item);
  const rows = [...all.values()].sort(byId);
  const has = (snapshot, id) => snapshot?.items.some((item) => item.id === id);
  const cell = (snapshot, id, appeared) => !snapshot
    ? h('td', { class: 'cell no' }, '')
    : h('td', { class: `cell ${has(snapshot, id) ? 'yes' : 'no'} ${appeared ? 'appeared' : ''}` }, has(snapshot, id) ? '\u25cf' : '\u2014');
  const column = (title, snapshot, missing) => h('th', { class: 'cell' }, title,
    h('small', null, snapshot ? `${snapshot.items.length} at ${clock(snapshot.at)}` : missing));

  let verdict;
  if (after) {
    const added = after.items.filter((item) => !has(before, item.id));
    const removed = (before?.items || []).filter((item) => !has(after, item.id));
    if (school && has(after, school.id) && !has(before, school.id)) {
      verdict = `The refresh published the new school ${school.id} with parent ${school.parentId}.`;
    } else if (school && has(before, school.id)) {
      verdict = 'The new school was already in the published snapshot before this refresh: an earlier or scheduled refresh had published it.';
    } else if (added.length + removed.length === 0) {
      verdict = 'The refresh completed and the published snapshot is unchanged: there was nothing new to publish.';
    } else {
      verdict = `The refresh changed the published snapshot: ${added.length} added, ${removed.length} removed.`;
    }
    if (before && before.items.length === 0 && after.items.length > 0) {
      verdict += ` Before it, the aggregate listed no organizations for this store; all ${after.items.length} were published by this refresh.`;
    }
  } else if (school && live && before) {
    verdict = school.publishedBeforeRefresh
      ? 'A scheduled refresh ran between the two requests and already published the school.'
      : `The school is live in DMS (${live.items.length} organizations) but not in the published snapshot (${before.items.length}). It appears there only when a refresh has read the projection again.`;
  } else if (school && before && !accepted) {
    verdict = `The school was created in DMS. The live projection was not read completely after it, so only the published snapshot (${before.items.length} organizations) is shown; the school is ${has(before, school.id) ? 'already' : 'not'} in it.`;
  } else {
    verdict = 'Waiting for the refresh job.';
  }

  return h('div', { class: 'card', id: 'card-comparison' },
    h('div', { class: 'card-head' }, h('h2', null, 'Published snapshot and live data'), observedTag(), tickets([1437, 1441])),
    school && h('p', { class: 'source' }, `Demo school ${school.id}, "${school.name}", created ${clock(school.createdAt)} under ${school.parentName || 'district'} ${school.parentId}.`),
    accepted && h('dl', { class: 'facts' },
      acceptedFacts(accepted, 'the job status route'),
      h('dt', null, 'Job statuses'), h('dd', null, statusTrail(jobStatuses))),
    h('table', { class: 'compare' },
      h('thead', null, h('tr', null,
        h('th', null, 'Organization'),
        column('Published before', before, 'not read'),
        column('Live in DMS', live, 'not read in this session'),
        column('Published after', after, 'no refresh yet'))),
      h('tbody', null, rows.map((item) => {
        const isNew = school && item.id === school.id;
        return h('tr', { class: isNew ? 'new' : '' },
          h('td', null,
            h('span', { class: 'name' }, `${TYPE_NAMES[item.type] || item.type} \u00b7 ${item.name || '(no name)'} `),
            isNew && h('span', { class: 'flag' }, 'new school'),
            school && item.id === school.parentId && h('span', { class: 'flag soft' }, 'its parent'),
            h('div', { class: 'id' }, `${item.id}${item.parentId ? ` \u00b7 parent ${item.parentId}` : ''}`)),
          cell(before, item.id, false),
          cell(live, item.id, false),
          cell(after, item.id, isNew && has(after, item.id) && !has(before, item.id)));
      }))),
    rows.length === 0 && h('p', { class: 'muted' }, 'No organizations in any of the three readings.'),
    h('p', { class: 'verdict' }, verdict),
    note && h('p', { class: 'muted' }, note),
    h('p', { class: 'explain-line' }, explainedTag(),
      'Published columns come from the tenant aggregate, which serves the last successful refresh and never reads DMS while answering. ',
      'If a refresh fails, the previous complete snapshot stays published.'));
}

function tenantCard(tenant) {
  return h('div', { class: 'card', id: 'card-tenant' },
    h('div', { class: 'card-head' }, h('h2', null, `Tenant aggregate: every data store of "${tenant.tenant}"`), observedTag(), tickets([1441])),
    h('p', { class: 'source' }, `One job refreshed the tenant; read at ${clock(tenant.at)}. Job statuses: `, statusTrail(tenant.jobStatuses)),
    h('table', { class: 'plain' },
      h('thead', null, h('tr', null, ['Data store', 'Status', 'Template', 'Data store ID', 'Management ID', 'Before', 'After'].map((title) => h('th', null, title)))),
      h('tbody', null, tenant.stores.map((store) => h('tr', null,
        h('td', null, store.name),
        h('td', null, statusChip(store.status)),
        h('td', null, store.template ?? '\u2014'),
        h('td', { class: 'mono' }, store.dataStoreId ?? '\u2014'),
        h('td', { class: 'mono' }, store.manageId ?? '\u2014'),
        h('td', { class: 'num' }, store.before ?? '\u2014'),
        h('td', { class: 'num' }, store.after))))),
    h('p', { class: 'explain-line' }, explainedTag(), 'Tenant selection is routing and partitioning, not an authorization boundary: any caller with the scope can read any tenant.'));
}

function deletionCard(story) {
  const deletion = story.deletion;
  const title = deletion.outcome === 'absent' ? 'Recorded as absent: this catalog has no such managed record'
    : deletion.outcome === 'already-deleted' ? 'Already deleted: recorded as deleted'
    : deletion.outcome === 'deleted' ? 'Deleted, and confirmed'
    : 'Deletion in progress';
  return h('div', { class: 'card', id: 'card-deletion' },
    h('div', { class: 'card-head' }, h('h2', null, title), observedTag(), tickets([1438, 1439])),
    h('dl', { class: 'facts' },
      acceptedFacts(deletion.accepted, 'unexpected for a delete'),
      deletion.accepted && [
        h('dt', null, 'Job statuses'), h('dd', null, statusTrail(deletion.jobStatuses)),
        h('dt', null, 'Record statuses'), h('dd', null, statusTrail(deletion.recordStatuses)),
      ],
      deletion.tombstoneStatus && [h('dt', null, 'Managed record now'), h('dd', null, statusChip(deletion.tombstoneStatus), ' kept as a tombstone, with its identifiers')],
      deletion.ordinaryStatus && [h('dt', null, 'Ordinary registration'), h('dd', null, h('span', { class: `chip ${deletion.ordinaryStatus === 404 ? 'ok' : 'bad'}` }, `HTTP ${deletion.ordinaryStatus}`), deletion.ordinaryStatus === 404 ? ' gone' : ' still answering')],
      deletion.applicationOutcome && [h('dt', null, 'Its Ed-Fi API application'), h('dd', null, deletion.applicationOutcome)]),
    deletion.nameReuse && checkList([deletion.nameReuse]),
    h('p', { class: 'explain-line' }, explainedTag(), deletion.outcome === 'absent'
      ? 'A managed record is never purged, so a missing record means the ID was recorded in another catalog. It is recorded as absent, which is not the same as deleted, and nothing was sent to delete it.'
      : deletion.outcome === 'already-deleted'
        ? 'Something else deleted this store, for example 99-Cleanup.ps1. The dashboard sent no delete; it only recorded what the managed record reports.'
        : 'The worker drops the database only after checking its ownership marker. The name stays reserved so that a token or cached route for the deleted store can never reach a new database that reuses it.'));
}

function revealResult(operation) {
  const target = operation.state === 'failed' ? 'card-operation' : {
    'create-store': 'card-store', 'use-store': 'card-store', explore: 'card-organizations', refusals: 'card-refusals',
    'add-school': 'card-comparison', 'refresh-store': 'card-comparison', 'refresh-all': 'card-tenant', 'delete-store': 'card-deletion',
  }[operation.kind];
  $(target)?.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
}

// ---------------------------------------------------------------------------------------------
// Activity feed: appended and updated in place, so an expanded entry stays expanded
// ---------------------------------------------------------------------------------------------

function entryContent(entry) {
  const time = h('time', { title: entry.at }, clock(entry.at));
  if (entry.kind !== 'request') return h('div', { class: 'text' }, time, h('span', null, entry.text));
  return h('details', null,
    h('summary', null,
      time,
      h('span', { class: `target ${entry.target.toLowerCase()}` }, entry.target),
      h('span', { class: 'line' }, h('span', { class: 'method' }, entry.method), ` ${entry.path}`),
      h('span', { class: `status s${String(entry.status)[0]}` }, entry.status),
      h('span', { class: 'meta' },
        entry.observed && h('span', { class: 'observed' }, entry.observed),
        entry.count > 1 && h('span', null, `\u00d7${entry.count} polls, last ${clock(entry.lastAt)}`),
        h('span', null, `${entry.durationMs} ms`))),
    h('div', { class: 'bodies' },
      entry.location && h('div', null, h('h4', null, 'Location header'), h('pre', null, entry.location)),
      entry.requestBody && h('div', null, h('h4', null, 'Request body'), h('pre', null, entry.requestBody)),
      h('div', null, h('h4', null, entry.count > 1 ? 'Response body (latest)' : 'Response body'), h('pre', null, entry.responseBody || '(empty)'))));
}

function renderFeed(changed) {
  if (changed.length === 0) return;
  const list = $('feed');
  const pinned = list.scrollHeight - list.scrollTop - list.clientHeight < 60;
  for (const entry of changed) {
    let item = list.querySelector(`[data-id="${entry.id}"]`);
    const open = item?.querySelector('details')?.open;
    if (!item) {
      item = h('li', { 'data-id': entry.id });
      list.append(item);
    }
    item.className = `entry ${entry.kind} ${entry.tone}`;
    item.replaceChildren(entryContent(entry));
    if (open) item.querySelector('details').open = true;
  }
  if (pinned) list.scrollTop = list.scrollHeight;
}

// ---------------------------------------------------------------------------------------------
// Start
// ---------------------------------------------------------------------------------------------

function applyTheme(theme) {
  document.documentElement.dataset.theme = theme;
  $('theme-toggle').textContent = theme === 'dark' ? 'Light' : 'Dark';
}

function applyPresenter(on) {
  document.body.classList.toggle('presenter', on);
  $('presenter-toggle').setAttribute('aria-pressed', String(on));
}

applyTheme(recall('dashboard-theme') === 'dark' ? 'dark' : 'light');
applyPresenter(recall('dashboard-presenter') === 'on');
$('theme-toggle').addEventListener('click', () => {
  const next = document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark';
  applyTheme(next);
  remember('dashboard-theme', next);
});
$('presenter-toggle').addEventListener('click', () => {
  const on = !document.body.classList.contains('presenter');
  applyPresenter(on);
  remember('dashboard-presenter', on ? 'on' : 'off');
});
$('feed-support').addEventListener('change', (event) => $('feed').classList.toggle('hide-support', !event.target.checked));

// The process diagram stays on screen. Its height is published so that the activity feed sits
// below it and a result scrolled into view is not hidden behind it.
const diagramCard = document.querySelector('.diagram');
function publishDiagramHeight() {
  const pinned = getComputedStyle(diagramCard).position === 'sticky';
  const height = pinned ? Math.ceil(diagramCard.getBoundingClientRect().height) : 0;
  document.documentElement.style.setProperty('--diagram-height', height + 'px');
}
new ResizeObserver(publishDiagramHeight).observe(diagramCard);
window.addEventListener('resize', publishDiagramHeight);
publishDiagramHeight();

loadEnvironment();
pollState();
// The lifecycle state can change outside this page (the PowerShell demos share the environment).
setInterval(() => { if (!running()) loadEnvironment(); }, 20000);

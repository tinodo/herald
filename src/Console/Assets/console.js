(() => {
  'use strict';

  const REFRESH_MS = 30000;
  const PORTAL = 'https://portal.azure.com/';

  const $ = (id) => document.getElementById(id);
  const state = {
    busy: false,
    snapshot: null,
    known: new Set(),
    loaded: false,
  };

  const dateTime = new Intl.DateTimeFormat(undefined, {
    dateStyle: 'medium',
    timeStyle: 'short',
  });
  const clock = new Intl.DateTimeFormat(undefined, { timeStyle: 'medium' });

  class ApiError extends Error {
    constructor(message, kind, response) {
      super(message);
      this.kind = kind;
      this.response = response;
    }
  }

  function make(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }

  function clear(node) {
    while (node.firstChild) node.removeChild(node.firstChild);
  }

  async function api(path) {
    let response;
    try {
      response = await fetch(path, {
        credentials: 'same-origin',
        redirect: 'manual',
        cache: 'no-store',
      });
    } catch (error) {
      throw new ApiError('The console cannot be reached.', 'network');
    }
    if (response.type === 'opaqueredirect' || response.status === 401) {
      throw new ApiError('Your sign-in has expired.', 'session', response);
    }
    if (response.status === 403) {
      throw new ApiError('This account is not allowed to use the console.', 'forbidden', response);
    }
    if (!response.ok) {
      throw new ApiError(`The request failed (${response.status}).`, 'http', response);
    }
    return response;
  }

  function formatTime(value) {
    const date = new Date(value);
    return Number.isNaN(date.getTime()) ? 'unknown' : dateTime.format(date);
  }

  function ago(value) {
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return 'unknown';
    const seconds = Math.max(0, Math.round((Date.now() - date.getTime()) / 1000));
    if (seconds < 45) return 'just now';
    const minutes = Math.round(seconds / 60);
    if (minutes < 60) return `${minutes} min ago`;
    const hours = Math.round(minutes / 60);
    if (hours < 48) return `${hours} h ago`;
    return `${Math.round(hours / 24)} days ago`;
  }

  function describeResource(id) {
    const marker = '/providers/';
    const at = id.lastIndexOf(marker);
    if (at < 0) return { name: id, type: '' };
    const parts = id.slice(at + marker.length).split('/');
    const types = parts.slice(1).filter((_, index) => index % 2 === 0);
    return { name: parts[parts.length - 1], type: [parts[0], ...types].join('/') };
  }

  function changeLabel(event) {
    if (event.type === 'feed.resource.deleted.v2' || event.operation === 'delete') return 'Deleted';
    if (event.operation === 'action') return 'Action performed';
    return 'Created or updated';
  }

  function destinationLabel(type) {
    switch (type) {
      case 'storage_queue': return 'Storage queue';
      case 'service_bus_queue': return 'Service Bus queue';
      case 'service_bus_topic': return 'Service Bus topic';
      case 'event_hub': return 'Event Hub';
      default: return type;
    }
  }

  function eventLabel(type) {
    switch (type) {
      case 'feed.resource.changed.v2': return 'changed';
      case 'feed.resource.deleted.v2': return 'deleted';
      case 'feed.subscription.connected.v2': return 'connected';
      default: return type;
    }
  }

  // Azure writes a record for every deployment it runs; they say nothing
  // about the workloads being watched, so they can be hidden.
  function isNoise(subject) {
    return typeof subject === 'string' && /\/providers\/Microsoft\.Resources\/deployments\//i.test(subject);
  }

  function setLive(ok, text) {
    $('live-dot').className = ok ? 'dot ok' : 'dot bad';
    $('live-text').textContent = text;
  }

  function showBanner(message, signIn) {
    $('banner-text').textContent = message;
    $('banner-action').hidden = !signIn;
    $('banner').hidden = false;
  }

  function hideBanner() {
    $('banner').hidden = true;
  }

  function renderCards(snapshot) {
    const queues = snapshot.queues;
    const feed = snapshot.feed;
    const registry = snapshot.registry;

    if (queues.ok) {
      const waiting = queues.items.filter((item) => !item.failed);
      const failed = queues.items.filter((item) => item.failed);
      const total = waiting.reduce((sum, item) => sum + item.approximateMessages, 0);
      const failedTotal = failed.reduce((sum, item) => sum + item.approximateMessages, 0);
      $('kpi-backlog').textContent = String(total);
      $('kpi-backlog-note').textContent = total === 0
        ? 'All caught up. Nothing is waiting.'
        : 'Events are waiting to be processed.';
      $('kpi-failed').textContent = String(failedTotal);
      $('kpi-failed-note').textContent = failedTotal === 0
        ? 'Nothing has failed.'
        : 'Messages the system could not process. They are kept for 7 days.';
      $('card-failed').className = failedTotal === 0 ? 'card' : 'card alert';
    } else {
      $('kpi-backlog').textContent = '?';
      $('kpi-backlog-note').textContent = 'The queues could not be read.';
      $('kpi-failed').textContent = '?';
      $('kpi-failed-note').textContent = 'The queues could not be read.';
      $('card-failed').className = 'card';
    }

    if (feed.ok) {
      $('kpi-archived').textContent = feed.truncated ? `${feed.archivedToday}+` : String(feed.archivedToday);
      if (feed.items.length > 0) {
        $('kpi-archived-note').textContent = `Latest ${ago(feed.items[0].observedAt)} (UTC day)`;
      } else {
        $('kpi-archived-note').textContent = 'No events in the last two days.';
      }
    } else {
      $('kpi-archived').textContent = '?';
      $('kpi-archived-note').textContent = 'The archive could not be read.';
    }

    if (registry.ok) {
      const total = registry.items.length;
      const active = registry.items.filter((entry) => entry.enabled && !entry.reviewExpired).length;
      const expired = registry.items.filter((entry) => entry.reviewExpired).length;
      $('kpi-registry').textContent = String(total);
      $('kpi-registry-note').textContent = total === 0
        ? 'No entries in the registry.'
        : `${active} active, ${expired} with an expired review`;
    } else {
      $('kpi-registry').textContent = '?';
      $('kpi-registry-note').textContent = 'The registry could not be read.';
    }
  }

  function renderQueues(snapshot) {
    const list = $('queues');
    clear(list);
    const queues = snapshot.queues;
    const byName = new Map(queues.items.map((item) => [item.name, item]));
    $('flow-q1').textContent = byName.has('herald-ingest') ? String(byName.get('herald-ingest').approximateMessages) : '?';
    $('flow-q2').textContent = byName.has('herald-canonical') ? String(byName.get('herald-canonical').approximateMessages) : '?';
    if (!queues.ok || queues.items.length === 0) {
      list.append(make('li', 'empty', 'The queues could not be read.'));
      return;
    }
    for (const item of queues.items) {
      const row = make('li');
      row.append(make('span', 'mono', item.name));
      let label;
      let kind;
      if (item.failed) {
        label = item.approximateMessages === 0 ? 'none failed' : `${item.approximateMessages} failed`;
        kind = item.approximateMessages === 0 ? 'chip ok' : 'chip bad';
      } else {
        label = item.exists
          ? (item.approximateMessages === 0 ? 'caught up' : `${item.approximateMessages} waiting`)
          : 'not created yet';
        kind = item.approximateMessages === 0 ? 'chip ok' : 'chip open';
      }
      row.append(make('span', kind, label));
      list.append(row);
    }
  }

  function emptyRow(body, columns, message) {
    const row = make('tr');
    const cell = make('td', 'empty', message);
    cell.colSpan = columns;
    row.append(cell);
    body.append(row);
  }

  function renderFeed(snapshot) {
    const body = $('feed-body');
    clear(body);
    const feed = snapshot.feed;
    if (!feed.ok) {
      $('feed-meta').textContent = '';
      emptyRow(body, 3, 'The archive could not be read right now.');
      return;
    }
    const hide = $('hide-noise').checked;
    const items = hide ? feed.items.filter((event) => !isNoise(event.subject)) : feed.items;
    const hidden = feed.items.length - items.length;
    $('feed-meta').textContent = `Newest ${feed.items.length}`
      + (hidden > 0 ? `, ${hidden} deployment records hidden` : '')
      + (feed.truncated ? ' (very large archive; the newest events may be missing)' : '');
    if (items.length === 0) {
      emptyRow(body, 3, feed.items.length === 0
        ? 'Herald has not archived any changes in the last two days.'
        : 'Only Azure deployment records in the newest events. Untick the box above to see them.');
      return;
    }
    for (const event of items) {
      const key = event.id;
      const row = make('tr');
      if (state.loaded && !state.known.has(key)) row.className = 'fresh';
      state.known.add(key);

      const when = make('td');
      when.append(make('span', '', ago(event.observedAt)));
      when.append(make('span', 'sub', formatTime(event.observedAt)));
      row.append(when);
      row.append(make('td', '', changeLabel(event)));
      const resource = describeResource(event.subject);
      const target = make('td');
      target.append(make('span', 'mono', resource.name));
      if (resource.type) target.append(make('span', 'sub', resource.type));
      row.append(target);
      body.append(row);
    }
    state.loaded = true;
  }

  function renderRegistry(snapshot) {
    const body = $('registry-body');
    clear(body);
    const registry = snapshot.registry;
    if (!registry.ok) {
      $('registry-meta').textContent = '';
      emptyRow(body, 4, 'The registry could not be read right now.');
      return;
    }
    $('registry-meta').textContent = registry.unreadable > 0
      ? `${registry.unreadable} entries could not be read`
      : '';
    if (registry.items.length === 0) {
      emptyRow(body, 4, 'No registry entries.');
      return;
    }
    for (const entry of registry.items) {
      const row = make('tr');

      const consumer = make('td');
      consumer.append(make('span', 'mono', entry.consumerId));
      consumer.append(make('span', 'sub', `${entry.entryId}, revision ${entry.revision}`));
      row.append(consumer);

      const destination = make('td');
      destination.append(make('span', '', destinationLabel(entry.destinationType)));
      destination.append(make('span', 'sub mono', entry.destinationName));
      row.append(destination);

      const scope = make('td');
      scope.append(make('span', '', `${entry.resourceGroups} resource group(s), ${entry.resourceTypes} resource type(s)`));
      scope.append(make('span', 'sub', `${entry.operations.join(', ')}; ${entry.eventTypes.map(eventLabel).join(', ')}`));
      row.append(scope);

      const status = make('td');
      status.append(make('span', entry.enabled ? 'chip ok' : 'chip expired', entry.enabled ? 'Enabled' : 'Disabled'));
      status.append(make(
        'span',
        entry.reviewExpired ? 'chip bad' : 'chip ok',
        entry.reviewExpired ? 'Review expired' : 'Review current'));
      status.append(make('span', 'sub', `Review ends ${formatTime(entry.reviewExpiresAt)}`));
      row.append(status);

      body.append(row);
    }
  }

  function setLink(id, href) {
    const link = $(id);
    if (typeof href === 'string' && href.startsWith(PORTAL)) {
      link.href = href;
      link.hidden = false;
      return true;
    }
    link.hidden = true;
    return false;
  }

  function renderLinks(snapshot) {
    const links = snapshot.links || {};
    const any = [setLink('link-workbook', links.workbook), setLink('link-rg', links.resourceGroup)].some(Boolean);
    $('links-empty').hidden = any;
  }

  function render(snapshot) {
    state.snapshot = snapshot;
    renderCards(snapshot);
    renderQueues(snapshot);
    renderFeed(snapshot);
    renderRegistry(snapshot);
    renderLinks(snapshot);
    $('who').textContent = snapshot.signedInAs ? `Signed in as ${snapshot.signedInAs}` : '';
  }

  function handleError(error) {
    setLive(false, 'Not connected');
    if (error instanceof ApiError && error.kind === 'session') {
      showBanner('Your sign-in has expired.', true);
    } else if (error instanceof ApiError) {
      showBanner(error.message, false);
    } else {
      showBanner('Something went wrong while reading the console.', false);
    }
  }

  async function refresh() {
    if (state.busy) return;
    state.busy = true;
    $('refresh').disabled = true;
    try {
      const response = await api('/api/snapshot');
      render(await response.json());
      hideBanner();
      setLive(true, `Live. Updated ${clock.format(new Date())}`);
    } catch (error) {
      handleError(error);
    } finally {
      state.busy = false;
      $('refresh').disabled = false;
    }
  }

  function start() {
    $('refresh').addEventListener('click', refresh);
    $('hide-noise').addEventListener('change', () => {
      if (state.snapshot) renderFeed(state.snapshot);
    });
    document.addEventListener('visibilitychange', () => {
      if (!document.hidden && $('auto').checked) refresh();
    });
    setInterval(() => {
      if (!document.hidden && $('auto').checked) refresh();
    }, REFRESH_MS);
    refresh();
  }

  start();
})();

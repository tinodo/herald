(() => {
  'use strict';

  const REFRESH_MS = 30000;
  const PORTAL = 'https://portal.azure.com/';
  const DOCS = 'https://tinodo.github.io/herald/';
  const SVG_NS = 'http://www.w3.org/2000/svg';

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
  const hourOfDay = new Intl.DateTimeFormat(undefined, { hour: 'numeric' });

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

  function svg(tag, attributes, text) {
    const node = document.createElementNS(SVG_NS, tag);
    for (const [name, value] of Object.entries(attributes || {})) {
      node.setAttribute(name, String(value));
    }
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

  function plural(count, one, many) {
    return `${count} ${count === 1 ? one : many}`;
  }

  function changeLabel(event) {
    if (event.type === 'feed.resource.deleted.v2' || event.operation === 'delete') return 'Deleted';
    if (event.operation === 'action') return 'Action performed';
    return 'Created or updated';
  }

  function changeChip(event) {
    const label = changeLabel(event);
    const kind = label === 'Deleted' ? 'chip bad' : label === 'Action performed' ? 'chip expired' : 'chip info';
    return make('span', kind, label);
  }

  const TYPE_LABELS = {
    'microsoft.storage/storageaccounts': 'Storage account',
    'microsoft.web/sites': 'Function or web app',
    'microsoft.web/serverfarms': 'App Service plan',
    'microsoft.operationalinsights/workspaces': 'Log Analytics workspace',
    'microsoft.insights/components': 'Application Insights',
    'microsoft.network/virtualnetworks': 'Virtual network',
    'microsoft.network/privateendpoints': 'Private endpoint',
    'microsoft.network/privatednszones': 'Private DNS zone',
    'microsoft.network/networkinterfaces': 'Network interface',
    'microsoft.network/networksecuritygroups': 'Network security group',
    'microsoft.eventgrid/systemtopics': 'Event Grid system topic',
    'microsoft.managedidentity/userassignedidentities': 'Managed identity',
    'microsoft.authorization/roleassignments': 'Role assignment',
    'microsoft.keyvault/vaults': 'Key vault',
    'microsoft.compute/virtualmachines': 'Virtual machine',
    'microsoft.cognitiveservices/accounts': 'Azure AI account',
  };

  function typeLabel(type) {
    return TYPE_LABELS[String(type).toLowerCase()] || String(type).split('/').pop();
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

  // One sentence that says whether Herald is working, so nobody has to read
  // every panel to find out. A queue of failed messages is a thing to look at,
  // not an emergency: those messages are kept for seven days and then go.
  function summarize(snapshot) {
    const { queues, feed, registry } = snapshot;
    const unreadable = [];
    if (!queues.ok) unreadable.push('the queues');
    if (!feed.ok) unreadable.push('the archive');
    if (!registry.ok) unreadable.push('the consumer registry');
    if (unreadable.length > 0) {
      return {
        tone: 'problem',
        icon: '!',
        title: 'Part of this page could not be read',
        detail: `Herald could not read ${unreadable.join(' and ')} just now. Try again in a moment; if it stays, check the dashboards.`,
      };
    }

    const attention = [];
    const failed = queues.items
      .filter((item) => item.failed)
      .reduce((sum, item) => sum + item.approximateMessages, 0);
    if (failed > 0) {
      attention.push(`${plural(failed, 'message was', 'messages were')} set aside after failing. The dashboards show when.`);
    }
    const expired = registry.items.filter((entry) => entry.reviewExpired).length;
    if (expired > 0) {
      attention.push(`${plural(expired, 'consumer has', 'consumers have')} an expired review.`);
    }
    if (attention.length > 0) {
      return { tone: 'attention', icon: '!', title: 'Herald is working, and something needs a look', detail: attention.join(' ') };
    }

    const waiting = queues.items
      .filter((item) => !item.failed)
      .reduce((sum, item) => sum + item.approximateMessages, 0);
    if (feed.items.length === 0 && feed.archivedToday === 0) {
      return {
        tone: 'good',
        icon: '\u2713',
        title: 'Herald is working and it is quiet',
        detail: 'No Azure change has been archived in the last two days.',
      };
    }
    const latest = feed.items.length > 0 ? ` The newest change was archived ${ago(feed.items[0].observedAt)}.` : '';
    const backlog = waiting > 0 ? ` ${plural(waiting, 'event is', 'events are')} on its way through.` : '';
    return {
      tone: 'good',
      icon: '\u2713',
      title: 'Herald is working',
      detail: `${plural(feed.archivedToday, 'change', 'changes')} archived today (UTC).${latest}${backlog}`,
    };
  }

  function renderStatus(snapshot) {
    const summary = summarize(snapshot);
    $('status').className = `status ${summary.tone}`;
    $('status-icon').textContent = summary.icon;
    $('status-title').textContent = summary.title;
    $('status-detail').textContent = summary.detail;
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
        : 'Messages set aside after failing five times. They are kept for 7 days.';
      $('card-failed').className = failedTotal === 0 ? 'card' : 'card alert';
      $('queues-note').hidden = failedTotal === 0;
    } else {
      $('kpi-backlog').textContent = '?';
      $('kpi-backlog-note').textContent = 'The queues could not be read.';
      $('kpi-failed').textContent = '?';
      $('kpi-failed-note').textContent = 'The queues could not be read.';
      $('card-failed').className = 'card';
      $('queues-note').hidden = true;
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

  function hourLabel(generatedAt, index, count) {
    if (index === count - 1) return 'now';
    const start = new Date(generatedAt).getTime() - (count - index) * 3600000;
    return hourOfDay.format(new Date(start));
  }

  // Bars are counted by the hour Herald wrote each event to its archive. They
  // are drawn as SVG built from DOM calls, so no markup is ever parsed.
  function renderActivity(snapshot) {
    const host = $('activity-chart');
    clear(host);
    const feed = snapshot.feed;
    const counts = feed.ok && Array.isArray(feed.hourlyCounts) ? feed.hourlyCounts : [];
    if (counts.length === 0) {
      host.append(make('p', 'note', feed.ok ? 'There is no activity data yet.' : 'The archive could not be read, so there is no activity to show.'));
      $('activity-summary').textContent = '';
      $('activity-meta').textContent = '';
      return;
    }

    const total = counts.reduce((sum, value) => sum + value, 0);
    const peak = Math.max(...counts);
    const peakIndex = counts.indexOf(peak);
    const width = counts.length * 20;
    const plotHeight = 96;
    const height = plotHeight + 24;
    const summary = total === 0
      ? 'Nothing was archived in the last 24 hours.'
      : `${plural(total, 'event', 'events')} archived in the last 24 hours. The busiest hour was ${hourLabel(snapshot.generatedAt, peakIndex, counts.length)} with ${peak}.`;

    const chart = svg('svg', {
      viewBox: `0 0 ${width} ${height}`,
      class: 'chart',
      role: 'img',
      'aria-label': `Events archived per hour, last 24 hours. ${summary}`,
    });
    counts.forEach((count, index) => {
      const barHeight = peak === 0 ? 0 : Math.max(count > 0 ? 3 : 0, Math.round((count / peak) * plotHeight));
      const bar = svg('rect', {
        x: index * 20 + 3,
        y: plotHeight - barHeight + 4,
        width: 14,
        height: barHeight,
        rx: 2,
        class: index === counts.length - 1 ? 'bar now' : 'bar',
      });
      bar.append(svg('title', {}, `${hourLabel(snapshot.generatedAt, index, counts.length)}: ${plural(count, 'event', 'events')}`));
      chart.append(bar);
    });
    chart.append(svg('line', { x1: 0, y1: plotHeight + 4, x2: width, y2: plotHeight + 4, class: 'axis-line' }));
    for (const index of [0, 6, 12, 18, counts.length - 1]) {
      chart.append(svg('text', {
        x: index * 20 + 10,
        y: height - 4,
        'text-anchor': 'middle',
        class: 'axis',
      }, hourLabel(snapshot.generatedAt, index, counts.length)));
    }
    host.append(chart);

    $('activity-summary').textContent = feed.truncated
      ? `${summary} The archive is very large, so these counts may be incomplete.`
      : summary;
    $('activity-meta').textContent = 'Counted when Herald wrote each event to its archive';
  }

  function barRows(host, title, subtitle, entries) {
    host.append(make('h3', '', title));
    if (subtitle) host.append(make('p', 'note', subtitle));
    if (entries.length === 0) {
      host.append(make('p', 'note', 'Nothing to show.'));
      return;
    }
    const most = Math.max(...entries.map((entry) => entry[1]));
    for (const [label, count] of entries) {
      const row = make('div', 'bar-row');
      row.append(make('span', 'label', label));
      const track = make('span', 'track');
      const fill = make('span', 'fill');
      fill.style.width = `${Math.max(4, Math.round((count / most) * 100))}%`;
      track.append(fill);
      row.append(track);
      row.append(make('span', 'count', String(count)));
      host.append(row);
    }
  }

  function tally(items, keyOf) {
    const counts = new Map();
    for (const item of items) {
      const key = keyOf(item);
      counts.set(key, (counts.get(key) || 0) + 1);
    }
    return [...counts.entries()].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]));
  }

  function visibleEvents(snapshot) {
    const feed = snapshot.feed;
    if (!feed.ok) return [];
    return $('hide-noise').checked ? feed.items.filter((event) => !event.deploymentRecord) : feed.items;
  }

  function renderBreakdown(snapshot) {
    const host = $('breakdown');
    clear(host);
    const events = visibleEvents(snapshot);
    if (!snapshot.feed.ok || events.length === 0) {
      host.append(make('p', 'note', 'Once Herald archives changes, what kind of change and which resource types show here.'));
      return;
    }
    const scope = $('hide-noise').checked ? 'without Azure deployment records' : 'with Azure deployment records';
    barRows(host, 'Kind of change', `In the newest ${events.length} archived events, ${scope}.`, tally(events, changeLabel));
    barRows(host, 'Resource types', '', tally(events, (event) => typeLabel(event.resourceType)).slice(0, 6));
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
    const items = visibleEvents(snapshot);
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
      const change = make('td');
      change.append(changeChip(event));
      row.append(change);
      const target = make('td');
      target.append(make('span', 'mono', event.resourceName));
      if (event.resourceType) target.append(make('span', 'sub', typeLabel(event.resourceType)));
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

  function setLink(id, href, prefix) {
    const link = $(id);
    if (typeof href === 'string' && href.startsWith(prefix)) {
      link.href = href;
      link.hidden = false;
      return true;
    }
    link.hidden = true;
    return false;
  }

  function renderLinks(snapshot) {
    const links = snapshot.links || {};
    const any = [
      setLink('link-workbook', links.workbook, PORTAL),
      setLink('link-rg', links.resourceGroup, PORTAL),
      setLink('link-docs', DOCS, DOCS),
    ].some(Boolean);
    $('links-empty').hidden = any;
  }

  function render(snapshot) {
    state.snapshot = snapshot;
    renderStatus(snapshot);
    renderCards(snapshot);
    renderActivity(snapshot);
    renderBreakdown(snapshot);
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
      if (!state.snapshot) return;
      renderFeed(state.snapshot);
      renderBreakdown(state.snapshot);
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

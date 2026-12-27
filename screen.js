const group = document.querySelector('#group');
const statusLine = document.querySelector('#state');
const body = document.querySelector('tbody');
const api = document.querySelector('#api');
const formatter = new Intl.NumberFormat('en-US', {minimumFractionDigits: 2, maximumFractionDigits: 2});
const money = value => value == null ? '—' : formatter.format(value / 100);
const reason = {
  timeout: 'Enrollment exceeded the deadline.',
  unavailable: 'The enrollment service is unavailable.',
  not_found: 'No enrollment snapshot is available.',
  invalid_contract: 'The seat counts did not pass validation.',
  revision_conflict: 'The seat counts refer to a different rate revision.'
};
let pending;

function display(data) {
  document.querySelector('#total').textContent =
    data?.totalHalalas == null ? '—' : 'SAR ' + money(data.totalHalalas);
  document.querySelector('#seats').textContent = data?.totalSeats ?? '—';
  document.querySelector('#revision').textContent = data?.revision ?? '—';
  body.replaceChildren(...(data?.rows ?? []).map(row => {
    const tr = document.createElement('tr');
    for (const value of [row.label, money(row.monthlyHalalas), row.seats, money(row.totalHalalas)]) {
      const td = document.createElement('td');
      td.textContent = value ?? '—';
      tr.appendChild(td);
    }
    return tr;
  }));
}

async function load() {
  pending?.abort();
  const current = pending = new AbortController();
  api.href = '/v1/groups/' + group.value + '/overview';
  display(null);
  statusLine.className = '';
  statusLine.textContent = 'Loading both services…';
  try {
    const response = await fetch(api.href, {signal: current.signal});
    if (!response.ok) throw new Error('Catalogue unavailable');
    const data = await response.json();
    if (current !== pending) return;
    display(data);
    statusLine.className = data.coverage;
    statusLine.textContent = data.coverage === 'complete'
      ? 'Rates and seat counts agree on revision ' + data.revision + '.'
      : (reason[data.enrollment] ?? 'Counts unavailable.') + ' Showing rates only.';
  } catch {
    if (current !== pending) return;
    display(null);
    statusLine.className = 'error';
    statusLine.textContent = 'Rates could not be confirmed. Check the services and refresh.';
  }
}

document.querySelector('form').addEventListener('submit', event => {
  event.preventDefault();
  load();
});
group.addEventListener('change', load);
load();

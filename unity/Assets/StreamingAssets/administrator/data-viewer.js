/* The Data view is read-only with respect to test administration. Mode switches
 * leave the participant session, timer and acquisition running. */
window.createDataViewer = ({command, refresh, escapeHtml: esc, token}) => {
  const $ = id => document.getElementById(id);
  let clientError = '';
  let state, visible = false, selected = '', session = '', page = 0, stream = 'events.ndjson';
  let profileSignature = '', listSignature = '', rowsSignature = '', requestBusy = false;
  let latestLive, detailsSnapshot, datasetVersion, fetchingDetails = false, retryDetailsAt = 0, detailsError = '';
  let taskId = '', detailTab = 'overview', detailPage = 0, outcome = 'All';
  let renderedReviewText, lastTaskRender, cachedReviewText, cachedReview;
  let chart = null, chartPosition = {key: '', index: 0};
  const number = (value, digits = 2) => typeof value === 'number' && Number.isFinite(value) ? value.toLocaleString(undefined, {maximumFractionDigits: digits}) : '—';
  const conditions = {WE_FT:'WE · Fixed targets', WE_MT:'WE · Moving targets', NE_FT:'NE · Fixed targets', NE_MT:'NE · Moving targets'};
  // A checkpoint may leave the selected review unchanged. Keep its parsed
  // object so chart and table rendering also retain focus and scroll position.
  const reviewOf = record => {
    const text = record?.review || '{}';
    if (text !== cachedReviewText) {
      cachedReviewText = text;
      try {cachedReview = JSON.parse(text);} catch {cachedReview = {};}
    }
    return cachedReview;
  };
  // Head tracker IMU files of one recording (review.headImu), kept beside the raw streams as CSV.
  const imuFiles = review => (review?.headImu?.files || []).filter(item => item?.file && typeof item.bytes === 'number');
  const fileSize = bytes => bytes >= 1048576 ? number(bytes / 1048576, 1) + ' MB' : number(bytes / 1024, 1) + ' KB';
  function imuSummary(review) {
    const files = imuFiles(review), unavailable = review?.headImu?.unavailable;
    if (!files.length) return unavailable ? `Head IMU · not recorded: ${unavailable}` : '';
    return 'Head IMU · ' + files.map(item => `${item.file} (${typeof item.samples === 'number' ? number(item.samples, 0) + ' samples, ' : ''}${fileSize(item.bytes)}${item.complete === false ? ', incomplete' : ''})`).join(' · ');
  }
  const currentRecord = () => state?.data?.profile?.sessions?.find(s => s.id === session);
  const currentReview = () => reviewOf(currentRecord());
  function attemptEligibility(attempt) {
    const blocker = currentRecord()?.analysisBlocker;
    return blocker ? {analysisEligibility:'Excluded', analysisReason:blocker} : {
      analysisEligibility:attempt.analysisEligibility || 'Needs analysis',
      analysisReason:attempt.analysisReason || 'Refresh the index to inspect saved interval markers.'
    };
  }
  function analysisSummary(record) {
    if (!record?.analysisEligibility) return '';
    return `<details><summary>Standard 300-second analysis · ${esc(record.analysisEligibility)}</summary><p>Recording · ${esc(record.analysisReason)}</p><p>Visit · ${esc(record.visitEligibility)}. ${esc(record.visitAnalysisReason)}</p></details>`;
  }
  const date = value => value ? new Date(value).toLocaleString() : 'No saved sessions';
  const renderedHtml = new WeakMap();
  const html = (id, text) => {
    const element = $(id);
    // Compare our input, not the browser's serialized HTML. SVG closing tags,
    // entities and boolean attributes normalize on insertion; comparing innerHTML
    // replaced unchanged controls mid-press on every 10–30 Hz live update.
    if (renderedHtml.get(element) !== text) {
      element.innerHTML = text;
      renderedHtml.set(element, text);
    }
  };
  function sessionOptions(records, activeDirectory, pendingDirectory) {
    const visits = new Map();
    for (const record of records) {
      const id = record.visitId || record.id;
      if (!visits.has(id)) visits.set(id, []);
      visits.get(id).push(record);
    }
    return [...visits.values()].map(runs => {
      const first = runs[runs.length - 1];
      const options = [...runs].reverse().map((r, i) => {
        const status = r.directory && r.directory === pendingDirectory ? 'Closed · awaiting index' :
          r.finalized === '1' ? 'Closed' : r.directory && r.directory === activeDirectory ? 'Recording' : 'Interrupted';
        return `<option value="${esc(r.id)}" ${r.id === session ? 'selected' : ''}>${i + 1} · ${esc(date(r.modifiedUtc))} · ${status}</option>`;
      }).join('');
      return `<optgroup label="Visit · ${esc(date(first.modifiedUtc))}">${options}</optgroup>`;
    }).join('');
  }
  function noteLabel(text) {
    if (/^synthetic calibration fixture accepted/i.test(text)) return 'Calibration accepted.';
    if (/^calibration: participant-\d+\.json.*sha-256/i.test(text)) return 'Participant calibration loaded.';
    return text;
  }
  async function act(action, payload = {}) {
    requestBusy = true; clientError = ''; $('dataError').hidden = true; $('dataStatus').textContent = 'Working…';
    try { await command(action, payload); await refresh(); }
    catch (error) { clientError = error.message; $('dataError').textContent = clientError; $('dataError').hidden = false; }
    finally { requestBusy = false; }
  }
  // ---- IMU data tab: one test's head IMU (or head position) as X, Y and Z against time.
  // The server reduces the recording's own files to at most 600 time columns of minimum,
  // maximum and mean; the band is the minimum-to-maximum range in a column, the line its mean.
  const motionSources = {
    accel: {label:'Accelerometer (head IMU)', unit:'', note:"Head tracker accelerometer on the tracker's own axes, in SteamVR's units (OpenVR does not document them)."},
    gyro: {label:'Gyroscope (head IMU)', unit:'', note:"Head tracker gyroscope on the tracker's own axes, in SteamVR's units (OpenVR does not document them)."},
    position: {label:'Head position', unit:'m', note:'Tracked head position in the room: X to the right, Y up, Z forward, in metres.'}
  };
  const motionRanges = [['test','This test'],['all','Whole recording'],['60','Last 60 seconds'],['10','Last 10 seconds']];
  const motionColors = {x:'var(--accent-text)', y:'var(--green)', z:'var(--amber)'};
  const shotColors = {Hit:'var(--green)', Miss:'var(--red)'};
  /** While the data shown is still being written, its graphs are re-read this often (ms). Each read only parses new rows. */
  const motionRefreshMs = 250;
  /** Plot geometry in SVG units, shared by drawing and by the hover readout. */
  const plotBox = {W:800, H:166, L:70, R:12, T:30, B:24};
  let motionChoice = '', motionRange = 'test', motionBusy = false, motionMessage = '', motionHover = null;
  let motionData = null, motionDataKey = '', motionLoadedKey = '', motionLoadedLive = false;
  const motionRun = () => (currentRecord()?.directory || '').split(/[\\/]/).pop();
  const motionAttempt = () => (currentReview().attempts || []).find(a => a.blockId === taskId);
  // The IMU when the recording has one; otherwise the tracked head position, which every recording has.
  const motionSource = () => motionChoice || (imuFiles(currentReview()).length ? 'accel' : 'position');
  const motionActive = () => { const record = currentRecord(); return !!record?.directory && record.directory === state?.data?.activeDirectory; };
  // The request for what is selected, or '' when "This test" is chosen for a test that never started.
  function motionQuery() {
    const run = motionRun();
    if (!run) return '';
    let query = `run=${encodeURIComponent(run)}&source=${motionSource()}`;
    if (motionRange === 'test') {
      const attempt = motionAttempt();
      if (typeof attempt?.startTicks !== 'number') return '';
      query += `&from=${attempt.startTicks}` + (typeof attempt.endTicks === 'number' ? `&to=${attempt.endTicks}` : '');
    } else if (motionRange !== 'all') query += `&window=${motionRange}`;
    return query;
  }
  const motionKey = () => motionQuery() || ['none', motionRun(), taskId, motionRange].join('|');
  // A finished test never changes; anything else in the recording being written does.
  const motionLive = () => motionActive() && !(motionRange === 'test' && typeof motionAttempt()?.endTicks === 'number');
  const motionCurrent = () => motionData && motionDataKey === motionKey() ? motionData : null;
  const motionSpan = data => [data.startSeconds, data.endSeconds > data.startSeconds ? data.endSeconds : data.startSeconds + 1];
  function motionScale(data, axis) {
    const series = data[axis], {W, H, L, R, T, B} = plotBox, [t0, t1] = motionSpan(data);
    let low = Math.min(...series.min), high = Math.max(...series.max);
    if (!series.min.length) { low = 0; high = 1; }
    const pad = high > low ? (high - low) * 0.06 : Math.abs(high) * 0.01 || 0.01;
    low -= pad; high += pad;
    return {low, high, x: value => L + (value - t0) / (t1 - t0) * (W - L - R), y: value => T + (high - value) / (high - low) * (H - T - B)};
  }
  // Shots drawn on the time axis: this test's in "This test", every test's otherwise.
  function motionShots(data) {
    const attempts = motionRange === 'test' ? [motionAttempt()] : currentReview().attempts || [], [t0, t1] = motionSpan(data);
    return attempts.flatMap(attempt => (attempt?.shotDetails || []).map(shot => ({number:shot.shotNumber, outcome:shot.outcome, blockId:attempt.blockId, seconds:(shot.monotonicTicks - data.originTicks) / 1e7})))
      .filter(shot => Number.isFinite(shot.seconds) && shot.seconds >= t0 && shot.seconds <= t1);
  }
  const tidy = value => String(parseFloat(value.toPrecision(4)));
  // Bin edges can put the first label a few milliseconds before zero; show that as 0.
  const seconds = (value, digits = 1) => number(Math.abs(value) < 0.05 ? 0 : value, digits) + ' s';
  function motionPlot(axis, data, source, shots) {
    const t = data.t, series = data[axis], {W, H, L, R, T, B} = plotBox, [t0, t1] = motionSpan(data);
    const {low, high, x, y} = motionScale(data, axis);
    const point = (time, value) => x(time).toFixed(1) + ' ' + y(value).toFixed(1);
    // Break the line wherever there is no data (an untracked head, or IMU rows saved only while aiming).
    const gap = Math.max(data.columnSeconds * 2.5, 0.2), runs = [];
    for (let i = 0; i < t.length; i++) { if (i === 0 || t[i] - t[i - 1] > gap) runs.push([]); runs[runs.length - 1].push(i); }
    const color = motionColors[axis];
    const paths = runs.map(run => {
      if (run.length === 1) { const i = run[0]; return `<path d="M${(x(t[i]) - 1).toFixed(1)} ${y(series.mean[i]).toFixed(1)}h2" stroke="${color}" stroke-width="2" fill="none"/>`; }
      const band = 'M' + run.map(i => point(t[i], series.max[i])).join('L') + 'L' + [...run].reverse().map(i => point(t[i], series.min[i])).join('L') + 'Z';
      return `<path d="${band}" fill="${color}" opacity="0.25"/><path d="M${run.map(i => point(t[i], series.mean[i])).join('L')}" stroke="${color}" stroke-width="1.5" fill="none"/>`;
    }).join('');
    const marks = shots.map(shot => `<path d="M${x(shot.seconds).toFixed(1)} ${H - B}v-9" stroke="${shotColors[shot.outcome] || 'var(--muted)'}" stroke-width="1.5"/>`).join('');
    return `<svg class="motion-plot" data-axis="${axis}" viewBox="0 0 ${W} ${H}" role="img" aria-label="${esc(source.label)} ${axis.toUpperCase()} against time"><path d="M${L} ${T}V${H - B}H${W - R}" stroke="var(--line2)" fill="none"/><text x="4" y="16" style="font-size:15px;fill:${color}">${axis.toUpperCase()}${esc(source.unit ? ' (' + source.unit + ')' : '')}</text><text x="${L - 6}" y="${T + 4}" text-anchor="end">${tidy(high)}</text><text x="${L - 6}" y="${H - B}" text-anchor="end">${tidy(low)}</text>${paths}${marks}<g class="motion-cursor" visibility="hidden" pointer-events="none"><line y1="${T}" y2="${H - B}"/><circle r="4" fill="${color}"/></g><text x="${L}" y="${H - 6}">${seconds(t0)}</text><text x="${(L + W - R) / 2}" y="${H - 6}" text-anchor="middle">${seconds((t0 + t1) / 2)}</text><text x="${W - R}" y="${H - 6}" text-anchor="end">${seconds(t1)}</text></svg>`;
  }
  // The tab's fixed part. Status, readout and plots are filled by renderMotion, so a live
  // refresh never rebuilds the controls under the pointer.
  function motionTab(attempt) {
    const files = imuFiles(currentReview()), code = state?.data?.profile?.participant?.code || '';
    const context = [`Participant ${code}`, conditions[attempt.condition] || attempt.condition, attempt.blockId, `recording ${motionRun()}`, files.length ? files.map(item => item.file).join(', ') : 'no head IMU file in this recording'];
    const options = (items, chosen) => items.map(([value, label]) => `<option value="${value}" ${value === chosen ? 'selected' : ''}>${esc(label)}</option>`).join('');
    return `<p class="subtle">${esc(context.join(' · '))}</p><div class="motion-controls"><div><label for="motionSource">Show</label><select id="motionSource">${options(Object.entries(motionSources).map(([key, item]) => [key, item.label]), motionSource())}</select></div><div><label for="motionRange">Range</label><select id="motionRange">${options(motionRanges, motionRange)}</select></div><button type="button" id="imuExportTest" class="ghost-btn" title="This test's IMU rows as a CSV, each row labelled with participant, visit, recording, condition and test">Export this test's IMU (CSV)</button><button type="button" id="imuExportAll" class="ghost-btn" title="One labelled CSV per test of this recording, with an index, in a ZIP">Export every test's IMU (ZIP)</button></div><p id="motionStatus" class="subtle" role="status"></p><div id="motionReadout" class="motion-readout"></div><div id="motionPlots"></div><details><summary>How this lines up with the other data</summary><p>An exported row starts with participantId, visitId, recording, condition and blockId: the same identifiers as the Results, Shots and Timeline sheets (recording is runId there). Its secondsSinceTestStart counts from this test's start marker, pauses included. monotonicTicks is the session clock, the same clock as monotonicTicks on the Shots sheet; the results workbook's Handoff sheet lists each test's start and end on that clock and its IMU file. Marks along the time axis are this test's shots: green hit, red miss, grey other. IMU rows are saved while a test, practice or the walkthrough's target scene runs.</p></details>`;
  }
  function applyMotionHover() {
    const readout = $('motionReadout');
    if (!readout) return;
    const data = motionCurrent(), plots = [...document.querySelectorAll('#motionPlots svg.motion-plot')];
    if (!data || !data.t.length || motionHover === null) {
      for (const svg of plots) svg.querySelector('.motion-cursor').setAttribute('visibility', 'hidden');
      html('motionReadout', data?.t.length ? '<span class="subtle">Move the pointer over a graph to read the values at that time.</span>' : '');
      return;
    }
    let low = 0, high = data.t.length - 1;
    while (high - low > 1) { const middle = (low + high) >> 1; if (data.t[middle] < motionHover) low = middle; else high = middle; }
    const i = Math.abs(data.t[low] - motionHover) <= Math.abs(data.t[high] - motionHover) ? low : high;
    // Over a gap the cursor follows the pointer and the readout says there is nothing to read.
    const near = Math.abs(data.t[i] - motionHover) <= Math.max(data.columnSeconds * 1.5, 0.1), time = near ? data.t[i] : motionHover;
    for (const svg of plots) {
      const scale = motionScale(data, svg.dataset.axis), cursor = svg.querySelector('.motion-cursor'), dot = cursor.querySelector('circle');
      cursor.setAttribute('visibility', 'visible');
      cursor.querySelector('line').setAttribute('x1', scale.x(time)); cursor.querySelector('line').setAttribute('x2', scale.x(time));
      dot.setAttribute('visibility', near ? 'inherit' : 'hidden');
      if (near) { dot.setAttribute('cx', scale.x(time)); dot.setAttribute('cy', scale.y(data[svg.dataset.axis].mean[i])); }
    }
    const unit = motionSources[data.source]?.unit || '';
    const shot = motionShots(data).reduce((best, item) => !best || Math.abs(item.seconds - time) < Math.abs(best.seconds - time) ? item : best, null);
    const shotNear = shot && Math.abs(shot.seconds - time) <= Math.max(data.columnSeconds * 1.5, 0.25);
    const cell = (label, value, note, color) => `<div><span>${esc(label)}</span><strong${color ? ` style="color:${color}"` : ''}>${esc(value)}</strong><small>${esc(note)}</small></div>`;
    html('motionReadout', cell(motionRange === 'test' ? 'Time in this test' : 'Time in recording', seconds(time, 2), near ? `average over ${tidy(data.columnSeconds)} s` : 'no data at this time') +
      ['x','y','z'].map(axis => near ? cell(axis.toUpperCase() + (unit ? ` (${unit})` : ''), tidy(data[axis].mean[i]), `${tidy(data[axis].min[i])} to ${tidy(data[axis].max[i])}`, motionColors[axis]) : cell(axis.toUpperCase(), '—', '', motionColors[axis])).join('') +
      cell('Nearest shot', shotNear ? `#${shot.number} · ${shot.outcome}` : '—', shotNear ? `at ${seconds(shot.seconds, 2)}${motionRange === 'test' ? '' : ' · ' + shot.blockId}` : 'none at this time'));
  }
  function renderMotion() {
    if (!$('motionPlots')) return;
    const source = motionSources[motionSource()], current = motionCurrent(), attempt = motionAttempt(), record = currentRecord();
    let status = motionMessage, plots = '';
    if (!motionQuery()) status = 'This test has no start marker (it was skipped or never started), so there is no interval to show. Choose Whole recording.';
    else if (!motionMessage && !current) status = 'Loading…';
    else if (current) {
      const origin = motionRange === 'test' ? "this test's start marker" : "the recording's first tracking sample";
      if (!current.t.length) status = `${current.file} has no rows in this range${motionSource() === 'position' ? '' : '. IMU rows are saved only while a test, practice or the target scene runs'}.`;
      else {
        status = `${source.label} · ${current.file} · time is seconds since ${origin} · ${motionLive() ? 'updating live' : 'not changing'}. ${source.note}${current.skippedRows ? ` ${number(current.skippedRows, 0)} rows with non-numeric values are not drawn.` : ''} Line: mean; band: lowest to highest value in each ${tidy(current.columnSeconds)} s step.`;
        const shots = motionShots(current);
        plots = `<div class="rate-chart">${['x','y','z'].map(axis => motionPlot(axis, current, source, shots)).join('')}</div>`;
      }
    }
    $('motionStatus').textContent = status;
    html('motionPlots', plots);
    applyMotionHover();
    const exportable = !!record && !motionActive() && imuFiles(currentReview()).length > 0 && !state?.data?.busy && !requestBusy;
    $('imuExportTest').disabled = !exportable || typeof attempt?.startTicks !== 'number';
    $('imuExportAll').disabled = !exportable;
  }
  async function loadMotion() {
    if (motionBusy || !visible || detailTab !== 'imu' || !session || !$('motionPlots')) return;
    const query = motionQuery(), key = motionKey(), live = motionLive();
    if (!query) return;
    // Data that has stopped changing is read once more after its last live read, then left alone.
    if (key === motionLoadedKey && !live && !motionLoadedLive) return;
    motionBusy = true;
    try {
      const response = await fetch('/api/motion?' + query, {headers:{'X-Elts-Token':token}, cache:'no-store'});
      if (!response.ok) throw new Error('the station answered ' + response.status);
      const result = await response.json();
      if (key !== motionKey()) return;
      if (result.ok) { motionData = result; motionDataKey = key; motionMessage = ''; }
      else { motionData = null; motionMessage = (result.message || 'Graph data is unavailable.') + (motionSource() === 'position' ? '' : ' Choose Head position to see the tracked head instead.'); }
      motionLoadedKey = key; motionLoadedLive = live;
    } catch (error) {
      if (key === motionKey()) { motionMessage = 'Graph data could not be loaded: ' + error.message; motionLoadedKey = key; motionLoadedLive = live; }
    } finally { motionBusy = false; renderMotion(); }
  }
  setInterval(loadMotion, motionRefreshMs);
  $('recordingsButton').addEventListener('click', () => {
    visible = !visible; $('dataWorkspace').hidden = !visible; $('workspace').hidden = visible;
    $('recordingsButton').textContent = visible ? 'Test administration' : 'Data';
    $('recordingsButton').setAttribute('aria-pressed', String(visible));
    if (visible) { $('dataSearch').focus(); act('refreshData', {id:selected}); }
  });
  $('dataSearch').addEventListener('input', () => { listSignature = ''; render(state); });
  $('dataRefresh').addEventListener('click', () => { profileSignature = ''; act('refreshData', {id:selected}); });
  $('dataFolder').addEventListener('click', () => act('openDataFolder'));
  function exportAction(action) {
    const scope = $('exportScope').value;
    const visit = state?.data?.profile?.sessions?.find(record => record.id === session)?.visitId;
    act(action, {scope, participant:selected, visit:visit || '', from:$('exportFrom').value, through:$('exportThrough').value});
  }
  $('dataExportAll').addEventListener('click', () => exportAction('exportResults'));
  $('previewResults').addEventListener('click', () => exportAction('previewResults'));
  $('rebuildIndex').addEventListener('click', () => act('refreshData', {id:selected, rebuild:true}));
  $('exportScope').addEventListener('change', () => { $('exportDates').hidden = $('exportScope').value !== 'dates'; });
  $('dataProfiles').addEventListener('click', event => {
    const button = event.target.closest('[data-profile-id]'); if (!button || requestBusy) return;
    selected = button.dataset.profileId; profileSignature = ''; session = ''; taskId = ''; listSignature = '';
    html('dataProfile', '<p role="status">Loading participant…</p>');
    act('viewParticipant', {id: selected});
  });
  const loadRows = () => act('viewDataRows', {session, stream, page});
  function removeData(participant) {
    if (requestBusy || state?.data?.busy) return;
    const profile = state?.data?.profile;
    const record = profile?.sessions?.find(s => s.id === session);
    if (!profile?.participant || (!participant && !record)) return;
    const subject = participant ? `participant ${profile.participant.code} and all ${profile.sessions.length} saved runs` : `the selected run (${date(record.modifiedUtc)}) for participant ${profile.participant.code}`;
    if (!window.confirm(`Remove ${subject} from the data viewer?\n\nThis removes their results. Refresh will not restore them. Original recording files and existing exports remain on disk. Active recordings cannot be removed.`)) return;
    act(participant ? 'removeParticipant' : 'removeRun', {id: participant ? selected : session, participant:selected, confirmed:true});
  }
  function downloadReview() {
    const review = currentReview();
    if (!review || !session) return;
    const columns = ['condition','blockId','status','hits','shots','activeSeconds','reason','scoreStatus','analysisEligibility','analysisReason'];
    // Quote the text and prevent spreadsheet interpretation of operator-entered reasons.
    const cell = value => '"' + String(value ?? '').replace(/^\s*[=+@-]/, match => "'" + match).replaceAll('"', '""') + '"';
    const rows = [columns, ...review.attempts.map(attempt => {
      const row = {...attempt,...attemptEligibility(attempt)};
      return columns.map(key => row[key]);
    })];
    const blob = new Blob(['\uFEFF' + rows.map(row => row.map(cell).join(',')).join('\r\n')], {type:'text/csv;charset=utf-8'});
    const url = URL.createObjectURL(blob), link = document.createElement('a');
    link.href = url; link.download = session + '-review.csv'; link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }
  $('dataProfile').addEventListener('click', event => {
    const button = event.target.closest('button'); if (!button) return;
    if (button.id === 'dataRemoveParticipant') removeData(true);
    if (button.id === 'dataRemoveRun') removeData(false);
    if (button.dataset.taskId) {taskId = button.dataset.taskId; detailPage = 0; renderTasks(currentReview());}
    if (button.dataset.detailTab) {detailTab = button.dataset.detailTab; detailPage = 0; renderTasks(currentReview());}
    if (button.id === 'detailPrevious' || button.id === 'detailNext') {detailPage = Math.max(0, detailPage + (button.id === 'detailNext' ? 1 : -1)); renderTasks(currentReview());}
    if (button.id === 'downloadReview') downloadReview();
    if (button.id === 'dataExportRaw') act('exportSessionRaw', {id:session, recovery:button.dataset.recovery === 'true'});
    if (button.id === 'dataExportImu') act('exportSessionImu', {id:session});
    if (button.id === 'imuExportTest') act('exportImuTests', {id:session, block:taskId});
    if (button.id === 'imuExportAll') act('exportImuTests', {id:session});
    if (button.dataset.detailTab === 'imu') loadMotion();
    if (button.id === 'dataVerify') act('verifyRecording', {id:session, participant:selected});
    if (button.id === 'dataLoadRows') {page = 0; loadRows();}
    if (button.id === 'dataPrevious') {page = Math.max(0, page - 1); loadRows();}
    if (button.id === 'dataNext') {page++; loadRows();}
  });
  $('dataProfile').addEventListener('change', event => {
    if (event.target.id === 'dataSession') {session = event.target.value; taskId = ''; page = 0; if (stream.endsWith('.csv')) stream = 'events.ndjson'; detailPage = 0; profileSignature = ''; rowsSignature = ''; render(state);}
    if (event.target.id === 'shotOutcome') {outcome = event.target.value; detailPage = 0; renderTasks(currentReview());}
    if (event.target.id === 'dataStream') {stream = event.target.value; page = 0; loadRows();}
    if (event.target.id === 'motionSource' || event.target.id === 'motionRange') {
      if (event.target.id === 'motionSource') motionChoice = event.target.value; else motionRange = event.target.value;
      motionMessage = ''; motionHover = null; renderMotion(); loadMotion();
    }
  });
  // Hovering any of the three graphs moves one cursor across all of them and fills the readout.
  $('dataProfile').addEventListener('pointermove', event => {
    const svg = event.target.closest?.('svg.motion-plot'), data = motionCurrent();
    if (!svg || !data) { if (motionHover !== null) { motionHover = null; applyMotionHover(); } return; }
    const box = svg.getBoundingClientRect(), [t0, t1] = motionSpan(data);
    const position = ((event.clientX - box.left) / box.width * plotBox.W - plotBox.L) / (plotBox.W - plotBox.L - plotBox.R);
    motionHover = t0 + Math.min(1, Math.max(0, position)) * (t1 - t0);
    applyMotionHover();
  });
  $('dataProfile').addEventListener('pointerleave', () => { if (motionHover !== null) { motionHover = null; applyMotionHover(); } });
  $('dataProfile').addEventListener('input', event => {
    if (event.target.id === 'chartTime') inspectChart(Number(event.target.value));
  });
  $('dataProfile').addEventListener('pointerdown', event => {
    const svg = event.target.closest('#ratePlot');
    if (!svg || event.button !== 0) return;
    svg.setPointerCapture(event.pointerId);
    inspectPointer(event, svg);
  });
  $('dataProfile').addEventListener('pointermove', event => {
    const svg = event.target.closest('#ratePlot');
    if (svg && (event.pointerType === 'mouse' || svg.hasPointerCapture(event.pointerId))) inspectPointer(event, svg);
  });
  $('dataProfile').addEventListener('pointerup', event => {
    const svg = event.target.closest('#ratePlot');
    if (svg?.hasPointerCapture(event.pointerId)) svg.releasePointerCapture(event.pointerId);
  });
  $('dataProfile').addEventListener('wheel', event => {
    if (!chart || !event.target.closest('.rate-chart')) return;
    // Normal vertical scrolling still moves the page. Horizontal scrolling or
    // Shift+wheel steps through bins without creating a page-scroll trap.
    if (!event.shiftKey && Math.abs(event.deltaX) <= Math.abs(event.deltaY)) return;
    const delta = event.deltaX || event.deltaY;
    if (!delta) return;
    event.preventDefault();
    inspectChart(chartPosition.index + Math.sign(delta));
  }, {passive:false});
  const metric = (label, value, unit, note = '') => `<div class="metric-card"><span>${esc(label)}</span><strong>${number(value)} <small>${esc(unit)}</small></strong>${note ? `<p>${esc(note)}</p>` : ''}</div>`;
  function rateChart(rows) {
    if (!rows.length) return '<p class="subtle">The timeline appears once active task time has been saved.</p>';
    const keys = ['hitsPerSecond','shotsPerSecond','missesPerSecond'];
    // Match the stylesheet's semantic chart tokens, including theme refinements.
    const theme = getComputedStyle(document.documentElement);
    const colors = ['--green','--accent-text','--amber'].map(token => theme.getPropertyValue(token).trim());
    const maximum = Math.max(1, ...rows.flatMap(r => keys.map(k => r[k] || 0)));
    const duration = rows.at(-1).second + rows.at(-1).exposureSeconds;
    // The chart is a visual overview; the adjacent table retains every exact bin.
    const paths = keys.map((key, i) => {
      let pen = false;
      const d = rows.map(r => {
        if (typeof r[key] !== 'number') {pen = false; return '';}
        const command = pen ? 'L' : 'M'; pen = true;
        // Each rate belongs to a whole exposure bin; steps avoid implying an
        // interpolated rate between observations and show single-bin tasks too.
        return `${command}${40 + r.second * 720 / duration},${155 - r[key] / maximum * 130} H${40 + (r.second + r.exposureSeconds) * 720 / duration}`;
      }).join(' ');
      return `<path d="${d}" fill="none" stroke="${colors[i]}" stroke-width="2.5"/>`;
    }).join('');
    return `<div class="rate-chart"><div class="chart-legend"><span>● Hits/s</span><span>● Shots/s</span><span>● Misses/s</span></div><svg id="ratePlot" viewBox="0 0 800 190" preserveAspectRatio="none" role="img" aria-label="Firing rates by active second"><path d="M40 20V155H770" stroke="var(--line2)" fill="none"/><text x="0" y="30">${number(maximum, 1)}</text><text x="15" y="157">0</text>${paths}<g class="chart-cursor" pointer-events="none"><rect id="chartBand" y="20" height="135"/><line id="chartCursor" y1="20" y2="155"/>${keys.map((key,i) => `<circle data-chart-dot="${key}" r="4" fill="${colors[i]}"/>`).join('')}</g><text x="40" y="182">0 s</text><text x="665" y="182">${number(duration)} active s</text></svg><div class="chart-scrubber"><label for="chartTime">Inspect active time</label><input id="chartTime" type="range" min="0" max="${rows.length - 1}" step="1" value="0" title="Use arrow keys or Shift + scroll to change the interval"><span id="chartInterval"></span></div><div class="chart-readout" aria-label="Values in the selected time interval">${['hits','shots','misses'].map(key => `<div><span>${key[0].toUpperCase() + key.slice(1)} in interval</span><strong data-chart-count="${key}">—</strong><small data-chart-rate="${key}">— /s</small></div>`).join('')}<div><span>Mean aim error</span><strong id="chartAimError">—</strong><small>degrees</small></div></div></div>`;
  }
  function mountChart(rows) {
    const svg = $('ratePlot');
    chart = svg && rows.length ? {svg, rows,
      duration: rows.at(-1).second + rows.at(-1).exposureSeconds,
      maximum: Math.max(1, ...rows.flatMap(r => ['hitsPerSecond','shotsPerSecond','missesPerSecond'].map(key => r[key] || 0)))} : null;
    const key = JSON.stringify([selected, session, taskId]);
    if (key !== chartPosition.key) chartPosition = {key, index:0};
    if (chart) inspectChart(chartPosition.index);
  }
  function inspectPointer(event, svg) {
    if (!chart || chart.svg !== svg) return;
    const bounds = svg.getBoundingClientRect();
    const time = Math.max(0, Math.min(chart.duration, ((event.clientX - bounds.left) / bounds.width * 800 - 40) / 720 * chart.duration));
    // Search actual interval starts, rather than rounding the mouse position.
    // That keeps boundary selection correct for a fractional final second.
    let low = 0, high = chart.rows.length;
    while (low < high) {
      const middle = (low + high) >>> 1;
      if (chart.rows[middle].second <= time) low = middle + 1;
      else high = middle;
    }
    inspectChart(Math.max(0, low - 1));
  }
  function inspectChart(index) {
    if (!chart || !Number.isFinite(index)) return;
    index = Math.max(0, Math.min(chart.rows.length - 1, Math.round(index)));
    // Pointer moves update only a few attributes/text nodes, never the plot or
    // task controls. Polling therefore cannot reset a drag or keyboard position.
    if (index === chart.index) return;
    chart.index = chartPosition.index = index;
    const row = chart.rows[index];
    const start = 40 + row.second / chart.duration * 720;
    const width = row.exposureSeconds / chart.duration * 720;
    const x = start + width / 2;
    $('chartBand').setAttribute('x', start); $('chartBand').setAttribute('width', width);
    $('chartCursor').setAttribute('x1', x); $('chartCursor').setAttribute('x2', x);
    const interval = `${number(row.second, 3)}–${number(row.second + row.exposureSeconds, 3)} active s (${number(row.exposureSeconds, 3)} s interval)`;
    $('chartInterval').textContent = interval;
    $('chartTime').value = index;
    const accessibleValues = [];
    for (const key of ['hits','shots','misses']) {
      const rate = row[`${key}PerSecond`];
      document.querySelector(`[data-chart-count="${key}"]`).textContent = number(row[key], 0);
      document.querySelector(`[data-chart-rate="${key}"]`).textContent = `${number(rate, 3)} /s`;
      const dot = chart.svg.querySelector(`[data-chart-dot="${key}PerSecond"]`);
      dot.style.display = typeof rate === 'number' && Number.isFinite(rate) ? '' : 'none';
      if (typeof rate === 'number' && Number.isFinite(rate)) {
        dot.setAttribute('cx', x); dot.setAttribute('cy', 155 - rate / chart.maximum * 130);
      }
      accessibleValues.push(`${key}: ${number(row[key], 0)}, ${number(rate, 3)} per second`);
    }
    $('chartAimError').textContent = number(row.meanAimErrorDeg, 3);
    $('chartTime').setAttribute('aria-valuetext', `${interval}; ${accessibleValues.join('; ')}`);
  }
  function detailTable(rows, columns) {
    const size = 25, pages = Math.max(1, Math.ceil(rows.length / size));
    detailPage = Math.min(detailPage, pages - 1);
    const displayed = rows.slice(detailPage * size, (detailPage + 1) * size);
    return `<div class="data-table"><table class="runs-table"><thead><tr>${columns.map(([,label]) => `<th scope="col">${esc(label)}</th>`).join('')}</tr></thead><tbody>${displayed.map(row => `<tr>${columns.map(([key]) => `<td>${typeof row[key] === 'number' ? number(row[key], 3) : esc(row[key] ?? '—')}</td>`).join('')}</tr>`).join('') || `<tr><td colspan="${columns.length}">No matching observations.</td></tr>`}</tbody></table></div><div class="data-actions detail-paging"><button id="detailPrevious" class="ghost-btn" ${detailPage === 0 ? 'disabled' : ''}>Previous</button><span>${rows.length} rows · Page ${detailPage + 1} of ${pages}</span><button id="detailNext" class="ghost-btn" ${detailPage + 1 >= pages ? 'disabled' : ''}>Next</button></div>`;
  }
  function renderTasks(review) {
    const element = $('taskExplorer');
    if (!element) return;
    const unchanged = lastTaskRender && lastTaskRender.element === element && lastTaskRender.review === review &&
      lastTaskRender.taskId === taskId && lastTaskRender.tab === detailTab && lastTaskRender.page === detailPage && lastTaskRender.outcome === outcome;
    if (unchanged) return;
    const attempts = review.attempts || [];
    if (!attempts.some(a => a.blockId === taskId)) taskId = attempts[0]?.blockId || '';
    const a = attempts.find(a => a.blockId === taskId);
    if (!a) {
      chart = null;
      html('taskExplorer', '<div class="data-empty"><h3>No saved tasks yet</h3></div>');
      lastTaskRender = {element, review, taskId, tab:detailTab, page:detailPage, outcome};
      return;
    }
    const taskButtons = attempts.map((task, i) => `<button type="button" class="task-choice" data-task-id="${esc(task.blockId)}"><small>ATTEMPT ${i + 1}</small><strong>${esc(conditions[task.condition] || task.condition)}</strong><span>${esc(task.status)} · ${number(task.activeSeconds)} s</span></button>`).join('');
    const tabs = [['overview','Overview'],['timeline','Timeline'],['shots','Shots'],['imu','IMU data'],['guide','Metric guide']].map(([key,label]) => `<button type="button" data-detail-tab="${key}">${label}</button>`).join('');
    let body = '';
    if (detailTab === 'overview') body = `<div class="metric-grid rates">${metric('Hits per second',a.hitsPerSecond,'hits/s',`${number(a.hits,0)} hit shots`)}${metric('Shots per second',a.shotsPerSecond,'shots/s',`${number(a.shots,0)} accepted shots`)}${metric('Misses per second',a.missesPerSecond,'misses/s',`${number(a.misses,0)} missed shots`)}${metric('Accuracy',a.accuracyPercent,'%', 'Hit shots ÷ accepted shots')}</div>${rateChart(a.seconds || [])}<h4>Shot precision</h4><div class="metric-grid">${metric('Mean shot error',a.meanShotErrorDeg,'°','Angle from target center')}${metric('95th percentile error',a.p95ShotErrorDeg,'°','95% of measured shot errors at or below')}${metric('Mean miss distance',a.meanMissOffsetMm,'mm','Target center to bore ray · misses only')}</div><h4>Aim stability & movement</h4><div class="metric-grid">${metric('Aim error variance',a.aimErrorVarianceDeg2,'deg²','Variation in target angular error')}${metric('Mean aim speed',a.meanAimSpeedDegPerSecond,'°/s','Angular travel over observed time')}${metric('Aim speed variability',a.aimSpeedVariabilityDegPerSecond,'°/s','Variation in motion speed')}</div><div class="coverage-strip"><strong>Measurement coverage</strong><span>${number(a.shotGeometryCount,0)} / ${number(a.shots,0)} shots with geometry</span><span>${number(a.aimCoveragePercent)}% aim motion coverage</span><span>${number(a.validAimObservations,0)} / ${number(a.aimObservations,0)} valid aim observations</span></div>`;
    if (detailTab === 'overview') body += `<h4>Hit regions & weapon</h4><div class="metric-grid">${metric('Head hits',a.headHits,'','3 damage each')}${metric('Body hits',a.bodyHits,'','2 damage each')}${metric('Limb hits',a.limbHits,'','1 damage each')}${metric('Cover hits',a.coverHits,'','Blocked shots')}${metric('Targets down',a.targetKills,'','Health reached zero')}${metric('Damage dealt',a.damageDealt,'','Synthetic damage')}${metric('Reloads',a.reloads,'','Manual reloads')}${metric('Dry fires',a.dryFires,'','Empty magazine attempts')}</div>`;
    if (detailTab === 'timeline') body = `<p class="subtle">Active time excludes pauses and includes seconds with zero shots.</p>${rateChart(a.seconds || [])}${detailTable(a.seconds || [], [['second','Active second'],['exposureSeconds','Duration (s)'],['hitsPerSecond','Hits/s'],['shotsPerSecond','Shots/s'],['missesPerSecond','Misses/s'],['coverHits','Cover hits'],['meanAimErrorDeg','Aim error (°)']])}`;
    if (detailTab === 'shots') body = `<label for="shotOutcome">Shot outcome</label><select id="shotOutcome">${['All','Hit','Cover','Miss','Unknown'].map(value => `<option ${outcome === value ? 'selected' : ''}>${value}</option>`).join('')}</select><p class="subtle">Shot error uses the hit target or the nearest visible target ahead.</p>${detailTable((a.shotDetails || []).filter(s => outcome === 'All' || s.outcome === outcome), [['shotNumber','Shot'],['activeSeconds','Active time (s)'],['outcome','Outcome'],['magazineBefore','Ammo before'],['magazineAfter','Ammo after'],['targetId','Target'],['hitRegion','Region'],['damage','Damage'],['remainingHealth','Health left'],['coverId','Cover'],['angularErrorDeg','Error (°)'],['centerOffsetMm','Center offset (mm)'],['edgeClearanceMm','Edge clearance (mm)'],['referenceTargetId','Reference target']])}`;
    if (detailTab === 'imu') body = motionTab(a);
    if (detailTab === 'guide') body = `<dl class="metric-guide"><dt>Rates & accuracy</dt><dd>Rates divide accepted shots, hit shots or misses by active task seconds. Accuracy is hit shots ÷ shots. Trigger lockout and invalid tracking are excluded.</dd><dt>Shot error & distance</dt><dd>Angular error measures the angle to the target center. Center offset is the perpendicular distance from the center to the forward bore ray, in millimetres. Edge clearance subtracts target radius, with a minimum of zero.</dd><dt>Aim variance</dt><dd>Sample variance (n−1) of target angular error, in squared degrees. Includes target switching. At least two valid observations with a reference target are needed.</dd><dt>Erratic aim</dt><dd>Aim speed variability is the duration-weighted standard deviation of angular speed. Together with mean speed and variance, it describes movement without assigning an arbitrary good/bad score. Deliberate target transitions can also increase it.</dd><dt>Coverage & gaps</dt><dd>Aim telemetry uses a configured frame cadence. Motion metrics never bridge pauses, invalid observations or excessive gaps. Low coverage limits interpretation; full raw tracking remains available.</dd><dt>Unavailable values</dt><dd>A dash means unavailable, including shots without geometry, tasks with no shots, skipped tasks and insufficient observations. Excel leaves these cells blank and SQL uses NULL.</dd></dl>`;
    // Keep navigation nodes in place even when a local selection changes. This
    // preserves keyboard focus and makes repeated/held presses reliable.
    html('taskExplorer', '<div id="taskChoices" class="task-choices" aria-label="Choose a task attempt"></div><div id="taskHeading"></div><nav id="detailTabs" class="detail-tabs" aria-label="Task data sections"></nav><div id="taskDetailBody" class="task-detail-body"></div>');
    html('taskChoices', taskButtons);
    html('detailTabs', tabs);
    for (const button of element.querySelectorAll('[data-task-id], [data-detail-tab]')) {
      const active = button.dataset.taskId ? button.dataset.taskId === taskId : button.dataset.detailTab === detailTab;
      button.classList.toggle('selected', active);
      button.setAttribute('aria-pressed', String(active));
    }
    const eligibility=attemptEligibility(a);
    html('taskHeading', `<div class="task-detail-heading"><div><h3>${esc(conditions[a.condition] || a.condition)}</h3><small>${esc(a.blockId)}</small></div><span class="task-status">${esc(a.status)} · ${number(a.activeSeconds)} active s</span></div>${a.reason ? `<p class="task-reason">${esc(a.reason)}</p>` : ''}<p class="subtle">Standard analysis · ${esc(eligibility.analysisEligibility)}. ${esc(eligibility.analysisReason)}</p>`);
    html('taskDetailBody', body);
    mountChart(a.seconds || []);
    lastTaskRender = {element, review, taskId, tab:detailTab, page:detailPage, outcome};
    renderMotion();
  }
  // Detailed historical records travel only when Data is visible and its
  // revision changes. Live status always takes precedence over stored details.
  async function loadDetails() {
    if (fetchingDetails || Date.now() < retryDetailsAt) return;
    fetchingDetails = true;
    try {
      const response = await fetch('/api/data', { headers: {'X-Elts-Token': token}, cache: 'no-store' });
      if (!response.ok) throw new Error('Could not load the recording index.');
      const received = await response.json();
      if (!received.details) throw new Error('Recording index is initializing.');
      if (latestLive?.data?.revision !== received.revision) return;
      detailsError = '';
      detailsSnapshot = received;
      if (visible) render(latestLive);
    } catch (error) {
      retryDetailsAt = Date.now() + 1000;
      detailsError = error.message;
    } finally { fetchingDetails = false; }
  }
  function clearSelection() {
    selected = ''; session = ''; taskId = ''; page = 0;
    profileSignature = ''; rowsSignature = ''; listSignature = '';
    renderedReviewText = cachedReviewText = cachedReview = lastTaskRender = chart = undefined;
    html('dataProfile', '<h2>Select a participant</h2>');
  }
  function render(current) {
    if (!current) return;
    // Local navigation can rerender the already merged view model.
    if (current !== state) latestLive = current;
    const live = latestLive || current;
    if (live.datasetRemoval && datasetVersion !== live.datasetRemoval.version) {
      datasetVersion = live.datasetRemoval.version;
      detailsSnapshot = undefined;
      clearSelection();
      html('dataProfiles', '');
    }
    state = live;
    if (live.data?.revision !== undefined && visible) {
      if (detailsSnapshot?.revision !== live.data.revision) loadDetails();
      state = {...live, data: {...detailsSnapshot?.details, ...live.data}};
    }
    const data = state.data;
    if (!data) {
      $('dataStatus').textContent = 'Data service unavailable. Close ELTS and run START-ELTS to rebuild.';
      return;
    }
    $('dataStatus').textContent = data.message || 'Preparing storage…';
    $('dataPath').textContent = data.path || '';
    $('dataError').textContent = clientError || data.error || detailsError;
    $('dataError').hidden = !$('dataError').textContent;
    const saveStatus = state.tools?.saveStatus || 'Waiting for checkpoint';
    const writerFault = /save failed/i.test(saveStatus);
    $('dataLive').hidden = !data.closedPendingDirectory && !writerFault && (!state.participant || state.canStartParticipant);
    $('dataLive').textContent = [state.participant && `Participant ${state.participant}`, state.runId,
      data.closedPendingDirectory ? 'Recording closed · awaiting index' : state.state, saveStatus].filter(Boolean).join(' · ');
    $('dataLive').classList.toggle('save-failed', writerFault);
    $('dataDownload').hidden = !state.downloadId || data.busy;
    if (!visible) $('recordingsButton').textContent = data.error ? 'Data !' : 'Data';
    $('recordingsButton').title = data.error || 'Browse participant data';
    $('dataDownload').href = state.downloadId ? `/api/download/${encodeURIComponent(state.downloadId)}?token=${encodeURIComponent(token)}` : '#';
    $('dataDownload').setAttribute('download', '');
    // Administration keeps its live updates; saved-data markup does no hidden
    // work while the participant view is on screen.
    if (!visible) return;
    ['dataRefresh','dataExportAll','rebuildIndex','previewResults'].forEach(id => $(id).disabled = data.busy || requestBusy);
    const profiles = (data.profiles || []).filter(p => String(p.code).toLowerCase().includes($('dataSearch').value.toLowerCase()));
    const list = JSON.stringify([profiles, selected, data.busy]);
    if (list !== listSignature) {
      listSignature = list;
      html('dataProfiles', profiles.map(p => `<button class="data-person ${p.id === selected ? 'selected' : ''}" data-profile-id="${esc(p.id)}" ${data.busy ? 'disabled' : ''}><strong>${esc(p.code)}</strong><small>${esc(p.sessions)} sessions · ${esc(date(p.modifiedUtc))}</small></button>`).join('') || '<p class="subtle">No matching participants. Refresh to index existing recordings.</p>');
    }
    const profile = data.profile;
    if (!profile?.participant || profile.participant.id !== selected) {
      if (selected && !requestBusy && !(data.profiles || []).some(p => p.id === selected)) clearSelection();
      else if (selected && !requestBusy && !data.busy && profile?.participant && profile.participant.id !== selected) {
        // A queued selection or a second dashboard may have changed the server's
        // open profile. Keep the requested ID for the next matching snapshot.
        profileSignature = ''; rowsSignature = ''; lastTaskRender = chart = undefined;
        html('dataProfile', '<p>Select the participant again to load their recordings.</p>');
      }
      return;
    }
    const sessions = profile.sessions || [];
    if (!sessions.some(s => s.id === session)) session = sessions[0]?.id || '';
    const record = sessions.find(s => s.id === session);
    const reviewText = record?.review || '{}';
    // Large reviews from other sessions do not belong in a high-frequency DOM
    // signature. Only navigation metadata and the selected review can change it.
    const signature = JSON.stringify([profile.participant, sessions.map(s => [s.id, s.visitId, s.modifiedUtc, s.finalized, s.integrityStatus, s.integrityCheckedUtc, s.visitEligibility, s.visitAnalysisReason]), session, data.activeDirectory, data.closedPendingDirectory]);
    if (signature !== profileSignature || reviewText !== renderedReviewText) {
      profileSignature = signature; rowsSignature = '';
      renderedReviewText = reviewText;
      const review = reviewOf(record);
      html('dataProfile', `<div class="data-heading"><div><h2>${esc(profile.participant.code)}</h2></div><div class="data-actions"><button id="dataRemoveParticipant" class="danger-btn">Remove participant data</button></div></div><label for="dataSession">Visit and recording</label><select id="dataSession">${sessionOptions(sessions, data.activeDirectory, data.closedPendingDirectory)}</select><div class="data-actions"><button id="downloadReview" class="ghost-btn">Review CSV</button><button id="dataVerify" class="ghost-btn">Verify checksums</button><button id="dataExportRaw" class="ghost-btn" data-recovery="${record?.finalized !== '1'}">${record?.finalized === '1' ? 'Raw archive' : 'Recovery copy'}</button><button id="dataExportImu" class="ghost-btn" title="Head tracker accelerometer and gyroscope samples as CSV">Head IMU CSV</button><button id="dataRemoveRun" class="danger-btn">Remove selected run</button></div><p class="subtle">Development recording · Study score unavailable. File checksums: ${esc(record?.integrityStatus || 'Unchecked')}${record?.integrityCheckedUtc ? ` · ${esc(date(record.integrityCheckedUtc))}` : ''}.${review.lastCheckpoint ? ` Last checkpoint · ${esc(review.lastCheckpoint.condition)} · ${esc(date(review.lastCheckpoint.savedUtc))}.` : ''}</p>${imuSummary(review) ? `<p class="subtle">${esc(imuSummary(review))}</p>` : ''}${analysisSummary(record)}<section id="taskExplorer" aria-label="Task results"></section><h3>Session notes</h3><ul class="data-notes">${(review.notes || []).map(note => note.text).filter(Boolean).map(text => `<li>${esc(noteLabel(text))}</li>`).join('') || '<li>No session notes.</li>'}</ul><details><summary>Explore original records</summary><p>Only complete records are shown.</p><label for="dataStream">Record stream</label><select id="dataStream">${['events.ndjson','samples.ndjson','targets.ndjson','session-summary.json',...imuFiles(review).map(item => item.file)].map(s => `<option ${s === stream ? 'selected' : ''}>${esc(s)}</option>`).join('')}</select><button id="dataLoadRows" class="ghost-btn">Load records</button><pre id="dataRawRows">Choose Load records.</pre><div class="data-actions"><button id="dataPrevious" class="ghost-btn" disabled>Previous</button><span id="dataPage">Page 1</span><button id="dataNext" class="ghost-btn" disabled>Next</button></div></details>`);
    }
    renderTasks(currentReview());
    $('dataRemoveParticipant').disabled = data.busy || requestBusy;
    $('dataRemoveRun').disabled = data.busy || requestBusy || !session;
    $('downloadReview').disabled = !currentReview().attempts?.length;
    const isActive = !!record?.directory && record.directory === data.activeDirectory;
    $('dataExportRaw').disabled = data.busy || requestBusy || !record || isActive;
    $('dataExportImu').disabled = data.busy || requestBusy || !record || isActive || !imuFiles(currentReview()).length;
    $('dataVerify').disabled = data.busy || requestBusy || record?.finalized !== '1';
    $('dataLoadRows').disabled = data.busy || requestBusy;
    const matchingRows = data.rowsSession === undefined || (data.rowsSession === session && data.rowsStream === stream && data.rowsPage === page);
    const loadedRows = matchingRows ? data.rows || [] : [];
    const rows = JSON.stringify([loadedRows, page, data.busy]);
    if (rows !== rowsSignature && $('dataRawRows')) {
      rowsSignature = rows;
      $('dataRawRows').textContent = loadedRows.map(row => {try {return JSON.stringify(JSON.parse(row.json), null, 2);} catch {return row.json;}}).join(stream.endsWith('.csv') ? '\n' : '\n\n') || 'No records loaded.';
      $('dataPrevious').disabled = data.busy || page === 0;
      $('dataNext').disabled = data.busy || loadedRows.length < 50;
      $('dataPage').textContent = `Page ${page + 1}`;
    }
    renderMotion();
  }
  return {render};
};

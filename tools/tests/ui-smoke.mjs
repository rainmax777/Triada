// Проверка разделов и окон после установки: страницы открываются без ошибок,
// кнопки разделов открывают окно с данными (не «Загрузка…» и не ошибка).
//
// Запуск (нужен работающий стенд и учётная запись владельца):
//   node tools/tests/ui-smoke.mjs --url http://127.0.0.1:5080 --login owner --password ...
// Логин и пароль можно задать переменными TRIADA_UI_LOGIN и TRIADA_UI_PASSWORD.
// Браузер: Chrome из стандартной папки, Edge или путь в CHROME_PATH.
//
// Для роли owner проверяет маршруты dashboard, monitoring, calendar, students,
// groups, payments, notifications и окна аналитики, самопроверки, пробных,
// листа ожидания, сверки оплат, конфликтов и импорта.

import { loginOptions, openBrowser, signIn, sleep } from './cdp.mjs';

const WIDTH = 1280;
const HEIGHT = 900;

const ROUTES = ['dashboard', 'monitoring', 'calendar', 'students', 'groups', 'payments', 'notifications'];
// Кнопка раздела и требуемый заголовок окна.
const ACTIONS = [
  { route: 'dashboard', act: 'analytics', title: 'Аналитика' },
  { route: 'monitoring', act: 'selfcheck', title: 'Самопроверка' },
  { route: 'students', act: 'trials', title: 'Пробные' },
  { route: 'groups', act: 'waitlist', title: 'Лист ожидания' },
  { route: 'payments', act: 'reconcile', title: 'Сверка оплат' },
  { route: 'calendar', act: 'conflicts', title: 'Конфликты' },
  { route: 'calendar', act: 'import', title: 'Импорт' }
];

async function main() {
  const { base, login, password } = loginOptions('http://127.0.0.1:5080');
  const ctx = await openBrowser({ width: WIDTH, height: HEIGHT });
  try {
    const { cdp } = ctx;
    const me = await signIn(cdp, base, login, password);
    console.log(`Проверка разделов · ${base} · роль ${me.role}`);
    if (me.mustChangePassword) {
      throw new Error('У этой учётной записи временный пароль: войдите вручную, смените пароль и повторите проверку.');
    }

    let failed = 0;
    const fail = (msg) => { failed++; console.log('  [fail] ' + msg); };

    if (me.role !== 'owner') {
      console.log('  Роль не owner: полная проверка окон не выполняется.');
    } else {
      for (const route of ROUTES) {
        const url = `${base}/?smoke=${encodeURIComponent(route)}#/${route}`;
        await cdp.send('Page.navigate', { url });
        const ready = await cdp.waitFor("!!document.querySelector('.topbar') && document.readyState === 'complete'");
        await sleep(600);
        if (!ready) { fail(`#/${route}: страница не загрузилась`); continue; }
        await cdp.waitFor("!document.body.textContent.includes('Загрузка…')", 6000);
        const m = await cdp.eval(`({
          title: document.querySelector('#page-title')?.textContent?.trim() || '',
          error: /Не удалось|Ошибка загрузки|Failed to fetch|NetworkError/.test(document.body.innerText || '')
        })`);
        if (!m.title) { fail(`#/${route}: нет заголовка`); continue; }
        if (m.error) { fail(`#/${route}: ошибка загрузки данных`); continue; }
        console.log(`  [ ok ] #/${route} · «${m.title}»`);
      }

      for (const a of ACTIONS) {
        const url = `${base}/?smoke=${encodeURIComponent(a.route)}#/${a.route}`;
        await cdp.send('Page.navigate', { url });
        await cdp.waitFor("!!document.querySelector('.topbar') && document.readyState === 'complete'");
        await sleep(600);
        const hasBtn = await cdp.waitFor(`!!document.querySelector('[data-act="${a.act}"]')`, 6000);
        if (!hasBtn) { fail(`#/${a.route}: нет кнопки «${a.title}»`); continue; }
        await cdp.eval(`document.querySelector('[data-act="${a.act}"]').click()`);
        const opened = await cdp.waitFor("!!document.querySelector('.modal-backdrop')", 6000);
        if (!opened) { fail(`#/${a.route}: окно «${a.title}» не открылось`); continue; }
        const settled = await cdp.waitFor(`(() => {
          const b = document.querySelector('.modal-backdrop .modal-body');
          if (!b) return false;
          const t = b.textContent || '';
          return !t.includes('Загрузка…') && !t.includes('Не удалось');
        })()`, 8000);
        const title = await cdp.eval("document.querySelector('.modal-backdrop .modal-head h3')?.textContent?.trim() || ''");
        if (!settled) { fail(`#/${a.route}: окно «${a.title}» не загрузило данные`); }
        else if (!title.includes(a.title)) { fail(`#/${a.route}: заголовок окна «${title}», ждали «${a.title}»`); }
        else { console.log(`  [ ok ] #/${a.route} → окно «${title}»`); }
        await cdp.eval("document.querySelector('.modal-backdrop .close')?.click()");
        await sleep(200);
      }

      // Список расписания: переключение на список и фильтр «Ближайшие».
      const calUrl = `${base}/?smoke=list#/calendar`;
      await cdp.send('Page.navigate', { url: calUrl });
      await cdp.waitFor("!!document.querySelector('.topbar') && document.readyState === 'complete'");
      await sleep(600);
      const hasView = await cdp.waitFor("!!document.querySelector('[data-view=\"list\"]')", 6000);
      if (!hasView) { fail('calendar: нет переключателя вида «Список»'); }
      else {
        await cdp.eval("document.querySelector('[data-view=\"list\"]').click()");
        const hasUpcoming = await cdp.waitFor("!!document.querySelector('[data-act=\"upcoming\"]')", 6000);
        if (!hasUpcoming) { fail('calendar: в списке нет кнопки «Ближайшие»'); }
        else { console.log('  [ ok ] calendar: список и кнопка «Ближайшие»'); }
      }
    }

    // Мобильное меню: свайп слева направо открывает меню и затемнение,
    // обратный свайп закрывает. Размер экрана и касания включаем через CDP.
    await cdp.send('Emulation.setDeviceMetricsOverride', {
      width: 390, height: 844, deviceScaleFactor: 1, mobile: true
    });
    await cdp.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 1 });
    await cdp.send('Page.navigate', { url: `${base}/?smoke=mobile#/notifications` });
    const mobileReady = await cdp.waitFor("!!document.querySelector('.topbar') && document.readyState === 'complete'");
    await sleep(600);
    const menuState = () => cdp.eval(`(() => {
      const sb = document.getElementById('sidebar');
      const sc = document.getElementById('scrim');
      const cs = getComputedStyle(sc);
      return {
        open: !!sb && sb.classList.contains('open'),
        scrim: !!sc && sc.classList.contains('show'),
        opacity: parseFloat(cs.opacity),
        transition: cs.transitionProperty,
        scrimDuration: parseFloat(cs.transitionDuration),
        sidebarDuration: sb ? parseFloat(getComputedStyle(sb).transitionDuration) : 0
      };
    })()`);
    const swipe = async (x1, x2, y = 420) => {
      await cdp.send('Input.dispatchTouchEvent', {
        type: 'touchStart', touchPoints: [{ x: x1, y, id: 1 }]
      });
      const steps = 8;
      for (let i = 1; i <= steps; i++) {
        await sleep(16);
        await cdp.send('Input.dispatchTouchEvent', {
          type: 'touchMove',
          touchPoints: [{ x: x1 + ((x2 - x1) * i) / steps, y, id: 1 }]
        });
      }
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
    };
    if (!mobileReady) { fail('mobile: страница не загрузилась на узком экране'); }
    else {
      await swipe(60, 300);
      await sleep(500);
      const opened = await menuState();
      if (!opened.open) { fail('mobile: свайп вправо не открыл меню'); }
      else if (!opened.scrim) { fail('mobile: после свайпа нет затемнения'); }
      else if (!opened.transition.includes('opacity') || !(opened.scrimDuration > 0)) { fail('mobile: у затемнения нет плавного перехода'); }
      else if (opened.scrimDuration !== opened.sidebarDuration) { fail(`mobile: затемнение (${opened.scrimDuration}s) и меню (${opened.sidebarDuration}s) идут с разной скоростью`); }
      else if (opened.opacity < 0.95) { fail(`mobile: затемнение не проявилось (opacity ${opened.opacity})`); }
      else { console.log('  [ ok ] mobile: свайп вправо открыл меню, затемнение проявилось'); }

      await swipe(320, 40);
      await sleep(500);
      const closed = await menuState();
      if (closed.open || closed.scrim) { fail('mobile: свайп влево не закрыл меню'); }
      else if (closed.opacity > 0.05) { fail(`mobile: затемнение не исчезло (opacity ${closed.opacity})`); }
      else { console.log('  [ ok ] mobile: свайп влево закрыл меню, затемнение исчезло'); }
    }

    if (cdp.exceptions.length > 0) {
      failed += cdp.exceptions.length;
      for (const ex of cdp.exceptions) console.log('  [fail] ошибка JS: ' + String(ex).split('\n')[0]);
    }

    console.log(failed === 0 ? '\nПроверка разделов пройдена.' : `\nПроблем: ${failed}.`);
    process.exitCode = failed === 0 ? 0 : 1;
  } finally {
    await ctx.close();
  }
}

main().catch((e) => {
  console.error('Ошибка: ' + e.message);
  process.exit(2);
});

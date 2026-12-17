// Проверка ширины на телефоне: страница не должна быть шире экрана.
//
// Запуск (нужен работающий стенд и любая учётная запись):
//   node tools/tests/ui-width.mjs --url http://127.0.0.1:5090 --login owner --password ...
// Логин и пароль можно задать переменными TRIADA_UI_LOGIN и TRIADA_UI_PASSWORD.
// Браузер: Chrome из стандартной папки, Edge или путь в CHROME_PATH.
//
// Скрипт открывает главные маршруты роли в окне 390×844 и сравнивает
// document.documentElement.scrollWidth с window.innerWidth.

import { loginOptions, openBrowser, signIn, sleep } from './cdp.mjs';

const WIDTH = 390;
const HEIGHT = 844;

const ROUTES = {
  owner: ['dashboard', 'calendar', 'students', 'notifications'],
  admin: ['dashboard', 'calendar', 'students', 'notifications'],
  trainer: ['dashboard', 'calendar', 'trainer-students', 'notifications'],
  student: ['me', 'me-schedule', 'me-subscriptions', 'notifications'],
  parent: ['me', 'me-schedule', 'me-subscriptions', 'notifications']
};

async function main() {
  const { base, login, password } = loginOptions('http://127.0.0.1:5090');
  const ctx = await openBrowser({ width: WIDTH, height: HEIGHT });
  try {
    const { cdp } = ctx;
    const me = await signIn(cdp, base, login, password);
    const routes = ROUTES[me.role];
    if (!routes) throw new Error(`Неизвестная роль: ${me.role}`);

    console.log(`Ширина окна ${WIDTH} px · ${base} · роль ${me.role}`);
    let failed = 0;
    for (const route of routes) {
      const url = `${base}/?width-check=${encodeURIComponent(route)}#/${route}`;
      await cdp.send('Page.navigate', { url });
      const ready = await cdp.waitFor("!!document.querySelector('.topbar') && document.readyState === 'complete'");
      await sleep(500);
      if (!ready) {
        console.log(`  [fail] #/${route}: страница не загрузилась`);
        failed++;
        continue;
      }
      const m = await cdp.eval(`({
        inner: window.innerWidth,
        page: document.documentElement.scrollWidth,
        title: document.querySelector('#page-title')?.textContent || ''
      })`);
      const ok = m.page <= m.inner + 1;
      if (!ok) failed++;
      console.log(`  ${ok ? '[ ok ]' : '[fail]'} #/${route} · «${m.title}» · экран ${m.inner}, страница ${m.page}`);
    }

    console.log(failed === 0 ? '\nПереполнения нет.' : `\nМаршрутов с переполнением: ${failed}.`);
    process.exitCode = failed === 0 ? 0 : 1;
  } finally {
    await ctx.close();
  }
}

main().catch((e) => {
  console.error('Ошибка: ' + e.message);
  process.exit(2);
});

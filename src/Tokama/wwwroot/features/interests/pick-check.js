// An answer posts and loads the page again, which closes every opened article. The pressed button is put back where it
// was in the window, so that the reader stays put. Without this script the page lands on the answered article.
(() => {
  const key = 'pick-check-place';
  document.addEventListener('submit', (ev) => {
    const form = ev.target;
    if (!form.matches('[data-answer]') || !ev.submitter) return;
    const place = [form.elements.position.value, ev.submitter.value, ev.submitter.getBoundingClientRect().top];
    sessionStorage.setItem(key, JSON.stringify(place));
  });
  const saved = sessionStorage.getItem(key);
  if (saved === null) return;
  sessionStorage.removeItem(key);
  const [position, answer, top] = JSON.parse(saved);
  // A task after the load: WebKit makes the browser's own jump to the address's #a… only after the load event, and
  // that jump would undo this.
  window.addEventListener('load', () => setTimeout(() => {
    const button = document.querySelector(`#a${Number(position)} button[value="${answer === 'yes' ? 'yes' : 'no'}"]`);
    if (!button) return;
    const move = (to) => window.scrollBy({ top: button.getBoundingClientRect().top - to, behavior: 'instant' });
    move(top);
    // The buttons of an opened article stood lower than the progress bar, which is back now: keep them above it.
    const bar = document.querySelector('.interests-check__bar');
    const room = bar.getBoundingClientRect().top - button.getBoundingClientRect().height;
    if (getComputedStyle(bar).position === 'sticky' && top > room) move(room);
  }, 0));
})();

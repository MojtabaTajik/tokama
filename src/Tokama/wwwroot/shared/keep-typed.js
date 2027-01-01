// A press loads the page again. What stands in the other forms marked data-keep goes with it, so that the server can show
// it again. Nothing of it is saved. Without this script only the pressed form is sent.
(() => {
  let reading = false; // new FormData() raises "formdata" too
  document.addEventListener('formdata', (ev) => {
    if (reading) return;
    reading = true;
    for (const form of document.querySelectorAll('form[data-keep]')) {
      if (form === ev.target) continue;
      const typed = new URLSearchParams(new FormData(form));
      typed.delete('__RequestVerificationToken');
      ev.formData.set(`kept-${form.dataset.keep}`, typed);
    }
    reading = false;
  });
})();

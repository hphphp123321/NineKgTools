// 配合 UnsavedChangesGuard。输入框的内容在离开输入框时才交给服务器，
// 还没交出去时刷新或关闭标签页，服务器不知道有修改，由这里询问。
(function () {
    let typing = null;

    document.addEventListener('input', e => {
        if (e.target.closest?.('[data-unsaved-guard]')) typing = e.target;
    }, true);

    const done = e => {
        if (e.target === typing) typing = null;
    };
    document.addEventListener('change', done, true);
    document.addEventListener('focusout', done, true);

    window.addEventListener('beforeunload', e => {
        if (!typing?.isConnected) return;
        e.preventDefault();
        e.returnValue = '';
    });

    // 站内跳转之前把正在输入的内容交出去。按浏览器的后退键时，焦点还留在输入框里。
    window.commitInput = () => {
        if (typing?.isConnected) typing.blur();
    };
})();

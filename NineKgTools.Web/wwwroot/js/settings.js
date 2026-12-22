function getUserAgent() {
    return navigator.userAgent;
}

// 改掉地址栏里的地址，不触发页面跳转。保留原来的 state，Blazor 用它判断前进还是后退。
window.replaceUrl = function (url) {
    history.replaceState(history.state, '', url);
};

window.themeInterop = {
    // 用 Cookie 而不是 localStorage：服务端渲染首屏时就能读到，刷新不会先显示深色再变浅。
    save: function (theme) {
        document.cookie = `NineKgTools.Theme=${encodeURIComponent(theme)}; path=/; max-age=31536000; samesite=lax`;
    }
};

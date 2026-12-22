function getUserAgent() {
    return navigator.userAgent;
}

// 改掉地址栏里的地址，不触发页面跳转。保留原来的 state，Blazor 用它判断前进还是后退。
window.replaceUrl = function (url) {
    history.replaceState(history.state, '', url);
};

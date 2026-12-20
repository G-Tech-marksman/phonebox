//go:build !windows

package main

import "errors"

var errWebViewUnavailable = errors.New("native WebView2 is only available on Windows")

func openWebView(url string) error {
	_ = url
	return errWebViewUnavailable
}

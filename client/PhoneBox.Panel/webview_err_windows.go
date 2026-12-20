//go:build windows

package main

import "errors"

var errWebViewUnavailable = errors.New("WebView2 runtime unavailable")

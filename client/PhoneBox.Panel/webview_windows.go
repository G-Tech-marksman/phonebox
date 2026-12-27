//go:build windows

package main

import (
	"fmt"

	"github.com/jchv/go-webview2"
)

func openWebView(url string) error {
	w := webview2.NewWithOptions(webview2.WebViewOptions{
		Debug:     false,
		AutoFocus: true,
		WindowOptions: webview2.WindowOptions{
			Title:  fmt.Sprintf("PhoneBox Panel #%d", appCounter()),
			Width:  1180,
			Height: 780,
			Center: true,
		},
	})
	if w == nil {
		return errWebViewUnavailable
	}
	defer w.Destroy()
	w.Navigate(url)
	w.Run()
	return nil
}

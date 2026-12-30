//go:build windows

package main

import (
	"fmt"
	"unsafe"

	"github.com/jchv/go-webview2"
	"golang.org/x/sys/windows"
)

var (
	user32             = windows.NewLazySystemDLL("user32.dll")
	procGetSystemMenu  = user32.NewProc("GetSystemMenu")
	procEnableMenuItem = user32.NewProc("EnableMenuItem")
	procDrawMenuBar    = user32.NewProc("DrawMenuBar")
	panelNativeHWND    uintptr
)

const (
	scClose     = 0xF060
	mfByCommand = 0x00000000
	mfEnabled   = 0x00000000
	mfGrayed    = 0x00000001
	mfDisabled  = 0x00000002
)

func applyNativeCloseLock(locked bool) {
	hwnd := panelNativeHWND
	if hwnd == 0 {
		return
	}
	hMenu, _, _ := procGetSystemMenu.Call(hwnd, 0)
	if hMenu == 0 {
		return
	}
	flags := uintptr(mfByCommand | mfEnabled)
	if locked {
		flags = uintptr(mfByCommand | mfGrayed | mfDisabled)
	}
	_, _, _ = procEnableMenuItem.Call(hMenu, scClose, flags)
	_, _, _ = procDrawMenuBar.Call(hwnd)
}

func openWebView(url string) error {
	// IconId 1 = RT_GROUP_ICON from rsrc_windows_amd64.syso (akavel/rsrc -ico only).
	w := webview2.NewWithOptions(webview2.WebViewOptions{
		Debug:     false,
		AutoFocus: true,
		WindowOptions: webview2.WindowOptions{
			Title:  fmt.Sprintf("PhoneBox Panel #%d", appCounter()),
			Width:  1180,
			Height: 780,
			Center: true,
			IconId: 1,
		},
	})
	if w == nil {
		return errWebViewUnavailable
	}
	defer w.Destroy()
	panelNativeHWND = uintptr(unsafe.Pointer(w.Window()))
	applyNativeCloseLock(panelCloseLocked.Load())
	w.Navigate(url)
	w.Run()
	panelNativeHWND = 0
	return nil
}

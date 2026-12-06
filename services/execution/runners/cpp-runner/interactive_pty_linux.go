package main

import (
	"fmt"
	"os"
	"syscall"
	"unsafe"
)

// Linux devpts; no shell, extra process, privileged mount or host device access.
func interactiveIoctl(file *os.File, request uintptr, argument unsafe.Pointer) error {
	raw, err := file.SyscallConn()
	if err != nil {
		return err
	}
	var result syscall.Errno
	if err = raw.Control(func(fd uintptr) {
		_, _, result = syscall.Syscall(syscall.SYS_IOCTL, fd, request, uintptr(argument))
	}); err != nil {
		return err
	}
	if result != 0 {
		return result
	}
	return nil
}

func resizeInteractivePTY(master *os.File, columns, rows int) error {
	size := struct{ Rows, Columns, X, Y uint16 }{uint16(rows), uint16(columns), 0, 0}
	return interactiveIoctl(master, syscall.TIOCSWINSZ, unsafe.Pointer(&size))
}

func openInteractivePTY(columns, rows int) (*os.File, *os.File, error) {
	// O_NONBLOCK registers the master with Go's poller, so closing it or
	// setting a deadline wakes a blocked reader/writer.
	fd, err := syscall.Open("/dev/ptmx", syscall.O_RDWR|syscall.O_NOCTTY|syscall.O_CLOEXEC|syscall.O_NONBLOCK, 0)
	if err != nil {
		return nil, nil, err
	}
	master := os.NewFile(uintptr(fd), "/dev/ptmx")
	fail := func(err error) (*os.File, *os.File, error) { _ = master.Close(); return nil, nil, err }
	var unlock int32
	if err := interactiveIoctl(master, syscall.TIOCSPTLCK, unsafe.Pointer(&unlock)); err != nil {
		return fail(err)
	}
	var number uint32
	if err := interactiveIoctl(master, syscall.TIOCGPTN, unsafe.Pointer(&number)); err != nil {
		return fail(err)
	}
	slave, err := os.OpenFile(fmt.Sprintf("/dev/pts/%d", number), os.O_RDWR|syscall.O_NOCTTY|syscall.O_CLOEXEC, 0)
	if err != nil {
		return fail(err)
	}
	if err := resizeInteractivePTY(master, columns, rows); err != nil {
		_ = slave.Close()
		return fail(err)
	}
	return master, slave, nil
}

func interactiveProcessAttributes() *syscall.SysProcAttr {
	return &syscall.SysProcAttr{Setsid: true, Setctty: true, Ctty: 0, Pdeathsig: syscall.SIGKILL}
}

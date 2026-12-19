package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math"
	"os"
	"strconv"
	"strings"
	"time"
)

const defaultHostReportPath = "/var/lib/taskforge/node-agent/host-report.json"

type wireGuardPeerReport struct {
	Endpoint        string   `json:"endpoint"`
	AllowedIPs      []string `json:"allowedIps"`
	LatestHandshake int64    `json:"latestHandshake"`
	ReceiveBytes    int64    `json:"receiveBytes"`
	TransmitBytes   int64    `json:"transmitBytes"`
}

type hostReport struct {
	CPUPercent    *float64   `json:"cpuPercent"`
	CPUCount      *int64     `json:"cpuCount"`
	MemoryUsed    *int64     `json:"memoryUsed"`
	MemoryTotal   *int64     `json:"memoryTotal"`
	DiskUsed      *int64     `json:"diskUsed"`
	DiskTotal     *int64     `json:"diskTotal"`
	UptimeSeconds *int64     `json:"uptimeSeconds"`
	TemperatureC  *float64   `json:"temperatureC"`
	MetricsAt     *time.Time `json:"metricsAt"`
	Error         string     `json:"error,omitempty"`
}

type networkReport struct {
	Hostname       string                `json:"hostname,omitempty"`
	Kernel         string                `json:"kernel,omitempty"`
	InternalIP     string                `json:"internalIp,omitempty"`
	VPNAddress     string                `json:"vpnAddress,omitempty"`
	VPNInterface   string                `json:"vpnInterface,omitempty"`
	Firewall       string                `json:"firewall,omitempty"`
	WireGuardPeers []wireGuardPeerReport `json:"wireGuardPeers"`
	HostReportedAt *time.Time            `json:"hostReportedAt"`
	Error          string                `json:"error,omitempty"`
}

type hostFile struct {
	ReportedAt   *time.Time            `json:"reportedAt"`
	Hostname     string                `json:"hostname"`
	TemperatureC *float64              `json:"temperatureC"`
	Firewall     string                `json:"firewall"`
	VPNAddress   string                `json:"vpnAddress"`
	VPNInterface string                `json:"vpnInterface"`
	Peers        []wireGuardPeerReport `json:"wireGuardPeers"`
	Errors       []string              `json:"errors"`
}

type kubeletSummary struct {
	Node struct {
		StartTime time.Time `json:"startTime"`
		CPU       struct {
			UsageNanoCores *uint64 `json:"usageNanoCores"`
		} `json:"cpu"`
		Memory struct {
			CapacityBytes   *uint64 `json:"capacityBytes"`
			UsageBytes      *uint64 `json:"usageBytes"`
			WorkingSetBytes *uint64 `json:"workingSetBytes"`
		} `json:"memory"`
		FS struct {
			CapacityBytes *uint64 `json:"capacityBytes"`
			UsedBytes     *uint64 `json:"usedBytes"`
		} `json:"fs"`
	} `json:"node"`
}

func (a *agent) populateNodeMetadata(ctx context.Context, n node, s *snapshot) {
	s.Network.Hostname = n.Metadata.Name
	s.Network.Kernel = n.Status.NodeInfo.KernelVersion
	s.Network.WireGuardPeers = []wireGuardPeerReport{}
	for _, address := range n.Status.Addresses {
		if address.Type == "InternalIP" {
			s.Network.InternalIP = address.Address
			break
		}
	}
	if a.singleCluster {
		a.populateKubeletMetrics(ctx, n, &s.Host)
	}
	a.populateHostFile(&s.Host, &s.Network)
}

func (a *agent) populateKubeletMetrics(ctx context.Context, n node, host *hostReport) {
	var summary kubeletSummary
	path := "/api/v1/nodes/" + a.nodeName + "/proxy/stats/summary"
	if err := a.kube.request(ctx, "GET", path, nil, &summary); err != nil {
		host.Error = boundedError(fmt.Errorf("kubelet stats: %w", err))
		return
	}
	now := time.Now().UTC()
	host.MetricsAt = &now
	if !summary.Node.StartTime.IsZero() && now.After(summary.Node.StartTime) {
		host.UptimeSeconds = int64Pointer(int64(now.Sub(summary.Node.StartTime) / time.Second))
	}
	host.CPUCount = cpuCountFromQuantity(n.Status.Capacity["cpu"])
	if host.CPUCount != nil && summary.Node.CPU.UsageNanoCores != nil && *host.CPUCount > 0 {
		value := float64(*summary.Node.CPU.UsageNanoCores) / 1e7 / float64(*host.CPUCount)
		host.CPUPercent = floatPointer(math.Max(0, math.Min(100, value)))
	}
	if summary.Node.Memory.WorkingSetBytes != nil {
		host.MemoryUsed = uint64PointerAsInt64(summary.Node.Memory.WorkingSetBytes)
	} else if summary.Node.Memory.UsageBytes != nil {
		host.MemoryUsed = uint64PointerAsInt64(summary.Node.Memory.UsageBytes)
	}
	host.MemoryTotal = uint64PointerAsInt64(summary.Node.Memory.CapacityBytes)
	host.DiskUsed = uint64PointerAsInt64(summary.Node.FS.UsedBytes)
	host.DiskTotal = uint64PointerAsInt64(summary.Node.FS.CapacityBytes)
}

func cpuCountFromQuantity(quantity string) *int64 {
	quantity = strings.TrimSpace(quantity)
	if quantity == "" {
		return nil
	}
	var value float64
	var err error
	if strings.HasSuffix(quantity, "m") {
		value, err = strconv.ParseFloat(strings.TrimSuffix(quantity, "m"), 64)
		value /= 1000
	} else {
		value, err = strconv.ParseFloat(quantity, 64)
	}
	if err != nil || value <= 0 || math.IsNaN(value) || math.IsInf(value, 0) {
		return nil
	}
	count := int64(math.Ceil(value))
	if count < 1 || count > 4096 {
		return nil
	}
	return &count
}

func (a *agent) populateHostFile(host *hostReport, network *networkReport) {
	path := os.Getenv("HOST_REPORT_FILE")
	if path == "" {
		path = defaultHostReportPath
	}
	file, err := os.Open(path)
	if err != nil {
		const message = "host telemetry open failed"
		host.Error = joinErrors(host.Error, message)
		network.Error = joinErrors(network.Error, message)
		return
	}
	defer file.Close()
	var report hostFile
	decoder := json.NewDecoder(io.LimitReader(file, 256<<10))
	decoder.DisallowUnknownFields()
	if err = decoder.Decode(&report); err != nil {
		message := "host telemetry JSON: " + boundedError(err)
		host.Error = joinErrors(host.Error, message)
		network.Error = joinErrors(network.Error, message)
		return
	}
	host.TemperatureC = report.TemperatureC
	network.HostReportedAt = report.ReportedAt
	if report.Hostname != "" {
		network.Hostname = report.Hostname
	}
	network.Firewall = report.Firewall
	network.VPNAddress = report.VPNAddress
	network.VPNInterface = report.VPNInterface
	if report.Peers != nil {
		network.WireGuardPeers = report.Peers
	}
	message := hostCollectorErrors(report.Errors)
	host.Error = joinErrors(host.Error, message)
	network.Error = joinErrors(network.Error, message)
}

// diagnosticError contains only source-controlled codes and numeric metadata.
// Never construct it from an external error, URL, path or response body.
type diagnosticError string

func (e diagnosticError) Error() string { return string(e) }

func boundedError(err error) string {
	if err == nil {
		return ""
	}
	var kubernetesError kubeError
	var diagnostic diagnosticError
	var text string
	switch {
	case errors.As(err, &kubernetesError):
		text = fmt.Sprintf("kubernetes_status_%d", kubernetesError.status)
	case errors.As(err, &diagnostic):
		text = string(diagnostic)
	case errors.Is(err, context.DeadlineExceeded):
		text = "deadline_exceeded"
	case errors.Is(err, context.Canceled):
		text = "canceled"
	default:
		text = fmt.Sprintf("%T", err)
	}
	if len(text) > 4000 {
		return text[:4000]
	}
	return text
}

func hostCollectorErrors(values []string) string {
	codes := make([]string, 0, min(len(values), 16))
	for _, value := range values {
		if len(codes) == 16 {
			codes = append(codes, "host_collector_errors_truncated")
			break
		}
		if validDiagnosticCode(value) {
			codes = append(codes, value)
		} else {
			codes = append(codes, "host_collector_error_hidden")
		}
	}
	return strings.Join(codes, "; ")
}

func validDiagnosticCode(value string) bool {
	if len(value) == 0 || len(value) > 128 {
		return false
	}
	for _, c := range value {
		if c != '_' && (c < 'a' || c > 'z') && (c < '0' || c > '9') {
			return false
		}
	}
	return true
}

func joinErrors(parts ...string) string {
	values := make([]string, 0, len(parts))
	for _, part := range parts {
		if strings.TrimSpace(part) != "" {
			values = append(values, strings.TrimSpace(part))
		}
	}
	text := strings.Join(values, "; ")
	if len(text) > 4000 {
		return text[:4000]
	}
	return text
}

func int64Pointer(value int64) *int64     { return &value }
func floatPointer(value float64) *float64 { return &value }
func uint64PointerAsInt64(value *uint64) *int64 {
	if value == nil || *value > math.MaxInt64 {
		return nil
	}
	converted := int64(*value)
	return &converted
}

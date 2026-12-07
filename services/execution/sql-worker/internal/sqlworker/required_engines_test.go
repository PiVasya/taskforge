package sqlworker

import "testing"

func TestRequiredEngineReadiness(t *testing.T) {
	ready := []map[string]any{
		{"engine": "sqlite", "ready": true, "profile": "sqlite-id"},
		{"engine": "postgresql", "ready": true, "profile": "postgres-id"},
		{"engine": "mysql", "ready": true, "profile": "mysql-id"},
	}
	if !requiredEnginesReady(ready) {
		t.Fatal("all registered providers must be ready")
	}
	for i, status := range ready {
		absent := append([]map[string]any{}, ready[:i]...)
		absent = append(absent, ready[i+1:]...)
		if requiredEnginesReady(absent) {
			t.Fatal("missing engine reported ready")
		}
		status["ready"] = false
		if requiredEnginesReady(ready) {
			t.Fatal("unavailable engine reported ready")
		}
		status["ready"] = true
		profile := status["profile"]
		status["profile"] = ""
		if requiredEnginesReady(ready) {
			t.Fatal("unregistered engine reported ready")
		}
		status["profile"] = profile
	}
}

func TestRequiredEngineConfiguration(t *testing.T) {
	t.Setenv("SQL_REQUIRE_ALL_ENGINES", "1")
	t.Setenv("SQL_POSTGRES_HOST", "sql-postgres")
	t.Setenv("SQL_MYSQL_HOST", "")
	if _, err := LoadConfig(); err == nil {
		t.Fatal("missing MySQL should reject mandatory config")
	}
	t.Setenv("SQL_MYSQL_HOST", "sql-mysql")
	c, err := LoadConfig()
	if err != nil || len(c.Engines) != 2 || !c.RequireAllEngines {
		t.Fatalf("mandatory configuration: %v", err)
	}
	t.Setenv("SQL_POSTGRES_HOST", "")
	if _, err := LoadConfig(); err == nil {
		t.Fatal("missing PostgreSQL should reject mandatory config")
	}
}

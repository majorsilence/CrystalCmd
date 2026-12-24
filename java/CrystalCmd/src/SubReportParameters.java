import com.google.gson.JsonElement;

import java.util.Map;

/**
 * Mirrors Majorsilence.CrystalCmd.Common.SubReportParameters.
 */
public class SubReportParameters {
    public String ReportName;
    public Map<String, JsonElement> Parameters;

    public String getReportName() {
        return ReportName;
    }

    public void setReportName(String reportName) {
        this.ReportName = reportName;
    }

    public Map<String, JsonElement> getParameters() {
        return Parameters;
    }

    public void setParameters(Map<String, JsonElement> parameters) {
        this.Parameters = parameters;
    }
}

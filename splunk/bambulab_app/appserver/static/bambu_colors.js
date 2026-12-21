/* Render validated RGB values as readable local color chips in Classic dashboards. */
require([
    "splunkjs/mvc",
    "splunkjs/mvc/tableview",
    "splunkjs/mvc/simplexml/ready!"
], function (mvc, TableView) {
    "use strict";

    const tableFields = {
        bambu_overview_inventory: ["Color (RGB)"],
        bambu_job_events: ["From", "To"],
        bambu_job_full_timeline: ["Details"],
        bambu_filament_inventory: ["Color"],
        bambu_filament_usage: ["Color"]
    };

    function displayText(value) {
        return Array.isArray(value) ? value.join(" · ") : String(value == null ? "" : value);
    }

    function linearChannel(code) {
        const channel = parseInt(code, 16) / 255;
        return channel <= 0.04045 ? channel / 12.92 : Math.pow((channel + 0.055) / 1.055, 2.4);
    }

    function contrastColor(rgb) {
        const luminance = 0.2126 * linearChannel(rgb.slice(1, 3)) +
            0.7152 * linearChannel(rgb.slice(3, 5)) +
            0.0722 * linearChannel(rgb.slice(5, 7));
        return luminance > 0.179 ? "#000000" : "#FFFFFF";
    }

    function createRenderer(fields) {
        const ColorRenderer = TableView.BaseCellRenderer.extend({
            canRender: function (cell) {
                return fields.indexOf(cell.field) !== -1 &&
                    /#[0-9A-Fa-f]{6}(?![0-9A-Fa-f])/.test(displayText(cell.value));
            },
            render: function ($td, cell) {
                const value = displayText(cell.value);
                const pattern = /#[0-9A-Fa-f]{6}(?![0-9A-Fa-f])/g;
                let cursor = 0;
                let match;
                $td.empty();

                while ((match = pattern.exec(value)) !== null) {
                    const rgb = match[0].toUpperCase();
                    $td.append(document.createTextNode(value.slice(cursor, match.index)));

                    // Only six validated hexadecimal digits are allowed into CSS.
                    // All search result text is inserted as text nodes, never HTML.
                    const chip = document.createElement("span");
                    chip.className = "bambu-color-chip";
                    chip.style.backgroundColor = rgb;
                    chip.style.color = contrastColor(rgb);
                    chip.textContent = rgb;
                    $td.append(chip);
                    cursor = pattern.lastIndex;
                }

                $td.append(document.createTextNode(value.slice(cursor)));
            }
        });
        return new ColorRenderer();
    }

    Object.keys(tableFields).forEach(function (id) {
        let component;
        try {
            component = mvc.Components.get(id);
        } catch (error) {
            // The component does not exist in this particular dashboard.
            return;
        }
        if (!component || typeof component.getVisualization !== "function") {
            return;
        }
        component.getVisualization(function (view) {
            // Different versions of the Classic Table wrapper expose the table
            // API either directly or through its underlying table object.
            const table = typeof view.addCellRenderer === "function" ? view : view.table;
            if (table && typeof table.addCellRenderer === "function") {
                table.addCellRenderer(createRenderer(tableFields[id]));
                if (typeof table.render === "function") {
                    table.render();
                }
            }
        });
    });
});
